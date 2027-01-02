import { getSessionInfo, query, type CanUseTool, type McpServerConfig, type Options, type Query, type SDKMessage, type SDKRateLimitInfo } from "@anthropic-ai/claude-agent-sdk/core";
import { isAbsolute, normalize } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { ClaudeConnection, type ClaudeConnectionOwner, failureText } from "./claudeConnection.js";
import { fallbackContextWindow } from "./claudeEvents.js";
import { ClaudeTodos, todoTools } from "./claudeTodos.js";
import { ProviderProcess } from "./process.js";
import { type Adapter, type AdapterHost, type BackgroundStopResult, type CompactionResult, type ComposerSuggestion, type ModelDescriptor, type PermissionMode, type Question, type SessionPoint, type Turn, type TurnRequest, type TurnResult, type UsageLimit, errorMessage, findMcpServerName, formatPrompt, isAllowed, isoTime, record, withTimeout } from "./protocol.js";

const readTools = new Set(["Read", "Glob", "Grep", "LS"]);

// How long a tool that the CLI uses by itself waits for a turn, in seconds. It is refused then, before the hook that waits
// is given up, which would let the tool run.
const turnDeadline = 60;
const hookTimeout = turnDeadline + 30;

// How long to wait before each look for the title of a session, in milliseconds.
const titleDelays = [0, 3000, 5000, 12_000];

const week = 7 * 24 * 60;

// The windows of a plan by their names in rate_limit_event.
const planWindows: Partial<Record<string, Pick<UsageLimit, "windowMinutes" | "model">>> = {
    five_hour: { windowMinutes: 5 * 60 },
    seven_day: { windowMinutes: week },
    seven_day_opus: { windowMinutes: week, model: "Opus" },
    seven_day_sonnet: { windowMinutes: week, model: "Sonnet" },
    seven_day_overage_included: { windowMinutes: week, model: "Fable" },
};

function sameExecutable(a: string, b: string): boolean {
    const left = normalize(a);
    const right = normalize(b);
    return process.platform === "win32" ? left.toLowerCase() === right.toLowerCase() : left === right;
}

export class ClaudeAdapter implements Adapter, ClaudeConnectionOwner {
    private sessionId?: string;
    private lastEntryId?: string;
    private connection?: ClaudeConnection;
    // The connection that was given up last. The next one resumes the same session, so it waits for this one to end.
    private closing: Promise<void> = Promise.resolve();
    private stopDiscovery?: () => Promise<void>;
    private mode: PermissionMode;
    private model?: string;
    private effort?: string;
    private skillNames = new Map<string, string>();
    private published?: ComposerSuggestion[];
    private limits: UsageLimit[] = [];
    // Whether the session has a title, or it is being looked for.
    private hasTitle = false;
    private readonly closed = new AbortController();
    readonly effectiveWindows = new Map<string, number>();
    readonly contextWindows = new Map<string, number>();
    readonly todos = new ClaudeTodos();

    constructor(readonly host: AdapterHost) {
        this.sessionId = host.options.externalSessionId;
        this.mode = host.options.permissionMode;
        this.model = host.options.model;
        this.effort = host.options.reasoningEffort;
    }

    get waitsForTurn(): boolean {
        return this.connection?.waitsForTurn === true;
    }

    get lastPoint(): SessionPoint | undefined {
        return this.sessionId && this.lastEntryId ? { sessionId: this.sessionId, entryId: this.lastEntryId } : undefined;
    }

    async open(): Promise<void> {
        const { executablePath } = this.host.options;
        if (!isAbsolute(executablePath) || sameExecutable(executablePath, process.execPath))
            throw new Error("Claude Code requires its own absolute CLI executable path.");
    }

    async listModels(providerId: string): Promise<ModelDescriptor[]> {
        return await this.discover(async messages => {
            const models = await messages.supportedModels();
            let index = 0;
            return models.map(model => {
                const isProviderDefault = model.value === "default";
                const displayName = /^(Opus|Sonnet|Fable|Haiku)\b/i.test(model.displayName)
                    ? "Claude " + model.displayName : model.displayName;
                return {
                    id: model.value,
                    providerId,
                    displayName,
                    shortName: displayName.replace(/^Claude\s+/i, "").replace(/\s+\([^)]*\)$/, ""),
                    reasoningEfforts: model.supportedEffortLevels ?? [],
                    isSecondary: !isProviderDefault && index++ >= 4,
                    isProviderDefault,
                    resolvedModelId: model.resolvedModel,
                    contextWindowTokens: fallbackContextWindow(model.resolvedModel ?? model.value),
                };
            });
        }, "Claude Code did not report its models.");
    }

    // Whether the session has told its commands, those of the project among them.
    get hasSuggestions(): boolean {
        return this.published !== undefined;
    }

    async listSuggestions(): Promise<ComposerSuggestion[]> {
        if (this.published) return this.published;
        return await this.discover(async messages => suggestions(await messages.supportedCommands()),
            "Claude Code did not report its capabilities.");
    }

    get isRunning(): boolean {
        return this.connection !== undefined;
    }

    async readLimits(): Promise<UsageLimit[]> {
        const limits = this.connection ? await planLimits(this.connection.messages)
            : await this.discover(planLimits, "Claude Code did not report its usage limits.");
        if (limits.length) this.limits = limits;
        return limits;
    }

    // What the plan said as it took or refused a request. A sign-in made for scripts has no other source.
    limitChanged({ status, rateLimitType, resetsAt, utilization }: SDKRateLimitInfo): void {
        const window = planWindows[rateLimitType ?? ""];
        if (!window) return;
        const isSame = (limit: UsageLimit) => limit.windowMinutes === window.windowMinutes && limit.model === window.model;
        const isReached = status === "rejected";
        if (!isReached && utilization === undefined && !this.limits.some(limit => isSame(limit) && limit.isReached)) return;
        const others = this.limits.filter(limit => !isSame(limit));
        this.limits = isReached || utilization !== undefined
            ? [...others, { ...window, usedPercent: isReached ? 100 : utilization! * 100, resetsAt: isoTime(resetsAt), isReached }] : others;
        this.host.publishLimits(this.limits);
    }

    private async discover<T>(read: (messages: Query) => Promise<T>, timeoutMessage: string): Promise<T> {
        await this.open();
        const abortController = new AbortController();
        // Start the SDK's control channel without yielding a user message.
        async function* idlePrompt() {
            if (!abortController.signal.aborted)
                await new Promise<void>(resolve => abortController.signal.addEventListener("abort", () => resolve(), { once: true }));
        }
        // The settings of a project can run commands, and nobody has sent the agent anything yet.
        const messages = this.startAlone(idlePrompt(), options => ({
            ...options, abortController,
            settingSources: ["user"], settings: { disableAllHooks: true }, settingsDelivery: "initialize",
        }));
        try {
            return await withTimeout(read(messages), 5000, timeoutMessage);
        } finally {
            abortController.abort();
            messages.close();
            this.stopDiscovery = undefined;
        }
    }

    async answer(prompt: string, instructions: string): Promise<string> {
        await this.open();
        const messages = this.startAlone(prompt, options => ({
            ...options,
            // The user's settings can hold how to reach the model. Their hooks and instructions are for their work.
            env: { ...options.env, CLAUDE_CODE_DISABLE_CLAUDE_MDS: "1" },
            settingSources: ["user"], settings: { disableAllHooks: true }, settingsDelivery: "initialize",
            model: "haiku", effort: "low", systemPrompt: instructions, tools: [], maxTurns: 1, persistSession: false,
            // Or it would ask for one itself.
            title: "Beutl",
        }));
        for await (const message of messages) {
            if (message.type !== "result") continue;
            if (message.subtype === "success" && !message.is_error) return message.result;
            throw new Error(failureText(message) || message.subtype);
        }
        throw new Error("Claude Code ended without a result.");
    }

    // Starts a CLI beside the session's connection. It runs until it is closed, or the adapter is.
    private startAlone(prompt: Parameters<typeof query>[0]["prompt"], configure: (options: Options) => Options): Query {
        let child: ProviderProcess | undefined;
        const messages = query({ prompt, options: configure(this.baseOptions(started => { child = started; })) });
        this.stopDiscovery = async () => {
            messages.close();
            await child?.stop();
        };
        return messages;
    }

    async run(turn: Turn): Promise<TurnResult> {
        return await this.runCore(turn, turn.request.isContinuation ? undefined : this.formatPrompt(turn.request));
    }

    async compact(turn: Turn): Promise<CompactionResult> {
        if (!this.sessionId && !this.host.options.forkFrom) return { status: "unsupported" };
        let compacted = false;
        const result = await this.runCore(turn, "/compact", () => { compacted = true; });
        return result.status === "completed" && !compacted ? { status: "unsupported" } : result;
    }

    private async runCore(turn: Turn, content?: string, onManualCompact?: () => void): Promise<TurnResult> {
        if (this.connection?.ignoresGrants && !this.connection.hasRunningWork) this.disconnect();
        let connection = this.connection;
        if (!connection) {
            await this.closing;
            if (turn.signal.aborted) return { status: "cancelled" };
            connection = this.connection = new ClaudeConnection(this,
                connection => query({ prompt: connection.input, options: this.options(connection) }));
        }
        const result = await connection.run(turn, content, onManualCompact);
        // The next turn starts the CLI anew after a failure, which a new sign-in or a repaired setting may have ended.
        if (result.status === "failed" && !connection.hasRunningWork) this.disconnect();
        else void this.publishLimits(connection);
        return result;
    }

    private async publishLimits({ messages }: ClaudeConnection): Promise<void> {
        const limits = await withTimeout(planLimits(messages), 5000, "").catch(() => []);
        if (!limits.length) return;
        this.limits = limits;
        this.host.publishLimits(limits);
    }

    private disconnect(gracePeriod = 1500): void {
        const connection = this.connection;
        if (!connection) return;
        this.connection = undefined;
        this.closing = connection.close(gracePeriod).catch(error => console.error(errorMessage(error)));
    }

    connectionEnded(connection: ClaudeConnection): void {
        if (this.connection === connection) this.disconnect();
    }

    async sessionStarted(messages: Query, message: Extract<SDKMessage, { type: "system"; subtype: "init" }>): Promise<void> {
        void this.watchTitle(message.session_id);
        const commands = await withTimeout(messages.supportedCommands(), 2000,
            "Claude Code did not report its commands.").catch(() => []);
        this.publishSuggestions(suggestions(commands, message.slash_commands, message.skills));
    }

    // Claude Code names a session in the first seconds of its first turn, and only writes the name down.
    private async watchTitle(sessionId: string): Promise<void> {
        if (this.hasTitle) return;
        this.hasTitle = true;
        try {
            for (const ms of titleDelays) {
                await delay(ms, undefined, { ref: false, signal: this.closed.signal });
                // Despite its name, it is also the title that Claude Code came up with. The summary can be a message instead.
                const title = (await getSessionInfo(sessionId, { dir: this.host.options.workingDirectory }))?.customTitle;
                if (!title) continue;
                this.host.publishTitle(title);
                return;
            }
        } catch { /* The next turn looks again, unless the session is closed. */ }
        this.hasTitle = false;
    }

    commandsChanged(message: Extract<SDKMessage, { type: "system"; subtype: "commands_changed" }>): void {
        this.publishSuggestions(suggestions(message.commands));
    }

    async steer(turn: Turn, request: TurnRequest): Promise<boolean> {
        return this.connection?.steer(turn, this.formatPrompt(request)) === true;
    }

    async stopBackgroundTask(toolCallId: string): Promise<BackgroundStopResult> {
        return await this.connection?.stopTask(toolCallId) ?? "unavailable";
    }

    private formatPrompt(request: TurnRequest): string {
        // Claude uses slash syntax for native skills. Keep ordinary text such as "$100" intact.
        return formatPrompt(request).replace(/^\$([\p{L}\p{N}_.:-]+)(?=\s|$)/u, (token, name: string) => {
            const skillName = request.providerSkills?.find(skill => skill.toLowerCase() === name.toLowerCase())
                ?? this.skillNames.get(name.toLowerCase());
            return skillName ? `/${skillName}` : token;
        });
    }

    private publishSuggestions(entries: ComposerSuggestion[]): void {
        this.published = entries;
        this.skillNames = new Map(entries.filter(entry => entry.kind === "skill").map(entry => [entry.name.toLowerCase(), entry.name]));
        this.host.publishSuggestions(entries);
    }

    async cancel(): Promise<boolean> {
        return await this.connection?.cancel() === true;
    }

    async close(): Promise<void> {
        this.closed.abort();
        this.disconnect(500);
        await Promise.all([this.stopDiscovery?.(), this.closing]);
    }

    async setMode(mode: PermissionMode): Promise<void> {
        if (mode === this.mode) return;
        this.mode = mode;
        // What was allowed for the session ends with the mode it was allowed in, and only a new CLI forgets it. While this one
        // has a command in the background, it asks for each call instead.
        if (this.connection?.hasGrants) {
            if (!this.connection.hasRunningWork) {
                this.disconnect();
                return;
            }
            this.connection.ignoresGrants = true;
        }
        await this.change(({ messages, canBypassPermissions }) => messages.setPermissionMode(permissionMode(mode, canBypassPermissions)));
    }

    async setModel(model?: string, effort?: string): Promise<void> {
        const [previousModel, previousEffort] = [this.model, this.effort];
        this.model = model;
        this.effort = effort;
        if (model !== previousModel) await this.change(({ messages }) => messages.setModel(model));
        if (effort !== previousEffort) await this.change(({ messages }) => messages.applyFlagSettings({ effortLevel: effortLevel(effort) ?? null }));
    }

    // Changes a setting of the open CLI. One that cannot take it gives way to a new one, which starts with it.
    private async change(apply: (connection: ClaudeConnection) => Promise<unknown>): Promise<void> {
        if (!this.connection) return;
        try {
            await withTimeout(apply(this.connection), 3000, "Claude Code did not take a changed setting.");
        } catch (error) {
            console.error(errorMessage(error));
            this.disconnect();
        }
    }

    saveSession(id: string): void {
        if (id && id !== this.sessionId) {
            this.sessionId = id;
            this.host.saveSessionId(id);
        }
    }

    saveEntry(id: string): void {
        this.lastEntryId = id;
    }

    private options(connection: ClaudeConnection): Options {
        const { forkFrom } = this.host.options;
        const servers = Object.fromEntries(this.host.options.mcpServers.map((server): [string, McpServerConfig] => [
            server.name, { type: "stdio", command: server.command, args: server.args, env: server.env },
        ]));
        connection.canBypassPermissions = this.mode === "fullAccess";
        return {
            ...this.baseOptions(child => { connection.process = child; }),
            model: this.model,
            effort: effortLevel(this.effort),
            // A session that branches off gets an ID of its own when it starts, which every later run resumes.
            ...(this.sessionId ? { resume: this.sessionId }
                : forkFrom && { resume: forkFrom.sessionId, resumeSessionAt: forkFrom.entryId, forkSession: true }),
            includePartialMessages: true,
            askWhenAutoModeCannotCheck: true,
            forwardSubagentText: true,
            promptSuggestions: this.host.options.predictsNextMessage,
            permissionMode: permissionMode(this.mode, connection.canBypassPermissions),
            allowDangerouslySkipPermissions: connection.canBypassPermissions,
            mcpServers: servers,
            mcpServersDelivery: "initialize",
            canUseTool: this.permission(connection),
            hooks: {
                PreToolUse: [{ onFailure: "block", timeout: hookTimeout, hooks: [async input => {
                    if (input.hook_event_name !== "PreToolUse") return {};
                    // The CLI goes on by itself after a command in the background. Its tools wait for the turn that records
                    // what they edit. Subagents have one, but for the ones of the CLI's own housekeeping.
                    const hasTurn = input.agent_id !== undefined
                        || await withTimeout(connection.whenTurn(), turnDeadline * 1000, "").then(() => true, () => false);
                    const asks = (this.mode === "supervised" || connection.ignoresGrants)
                        && !readTools.has(input.tool_name) && !todoTools.has(input.tool_name);
                    if (hasTurn && input.tool_name !== "AskUserQuestion" && !asks)
                        return {};
                    return {
                        hookSpecificOutput: {
                            hookEventName: "PreToolUse",
                            permissionDecision: hasTurn ? "ask" : "deny",
                            permissionDecisionReason: hasTurn ? undefined : "Beutl is not ready for this yet.",
                        },
                    };
                }] }],
            },
        };
    }

    private baseOptions(started: (child: ProviderProcess) => void): Options {
        const { executablePath, workingDirectory, environment } = this.host.options;
        return {
            pathToClaudeCodeExecutable: executablePath,
            cwd: workingDirectory,
            // Without this, newer models have no list of what is to do. They make one when the user asks for it, and until then it
            // costs next to nothing. A setting of the user's own comes first.
            env: { CLAUDE_CODE_ENABLE_TODO_TOOLS: "1", ...process.env, ...environment },
            settingSources: ["user", "project"],
            strictMcpConfig: true,
            spawnClaudeCodeProcess: ({ command, args, cwd, env, signal }) => {
                // The SDK wraps a CLI path that is a script, such as a .js file, in the current JS executable.
                // The embedded process is a .NET apphost, so always launch the explicitly resolved CLI.
                const cliArgs = sameExecutable(command, executablePath) ? args
                    : args[0] && sameExecutable(args[0], executablePath) ? args.slice(1) : undefined;
                if (!cliArgs) throw new Error("Claude SDK attempted to launch an unexpected executable.");
                const child = new ProviderProcess(
                    this.host, executablePath, [...(this.host.options.arguments ?? []), ...cliArgs], cwd, env);
                started(child);
                const stop = () => { void child.stop(); };
                signal.addEventListener("abort", stop, { once: true });
                void child.closed.then(() => signal.removeEventListener("abort", stop));
                if (signal.aborted) stop();
                return child.child;
            },
        };
    }

    private permission(connection: ClaudeConnection): CanUseTool {
        return async (name, input, options) => {
            const turn = options.agentID ? connection.turn : await connection.whenTurn();
            if (!turn || options.signal.aborted || turn.signal.aborted)
                return { behavior: "deny", message: "The turn was cancelled." };

            if (name === "AskUserQuestion")
                return await this.handleAskUserQuestion(turn, input, options.toolUseID);

            if (name === "Read" && turn.hasFile(input.file_path))
                return { behavior: "allow", updatedInput: input, toolUseID: options.toolUseID };

            const mcpServer = options.mcpServer;
            const mcpServerName = mcpServer
                ? (mcpServer.source === "dynamic" && this.host.options.mcpServers.some(server => server.name === mcpServer.name)
                    ? mcpServer.name : undefined)
                : findMcpServerName(this.host.options.mcpServers, name);
            const canAllowAlways = !options.suppressAlwaysAllowRule && !options.autoModeUnchecked;
            const decision = await turn.permission({
                toolName: name,
                mcpServerName,
                isReadOnly: readTools.has(name),
                description: options.title ?? options.description ?? options.decisionReason,
                options: [
                    { decision: "allowOnce", label: "Allow once" },
                    ...(canAllowAlways ? [{ decision: "allowAlways" as const, label: "Allow for session" }] : []),
                    { decision: "rejectOnce", label: "Reject once" },
                    { decision: "rejectAlways", label: "Reject for session" },
                ],
            });
            if (!isAllowed(decision))
                return { behavior: "deny", message: "Permission denied by Beutl.", toolUseID: options.toolUseID };
            const updatedPermissions = decision === "allowAlways" && canAllowAlways ? options.suggestions : undefined;
            if (updatedPermissions?.length) connection.hasGrants = true;
            return { behavior: "allow", updatedInput: input, toolUseID: options.toolUseID, updatedPermissions };
        };
    }

    private async handleAskUserQuestion(
        turn: Turn,
        input: Record<string, unknown>,
        toolUseID: string,
    ): Promise<Awaited<ReturnType<CanUseTool>>> {
        const questions = Array.isArray(input.questions) ? input.questions.flatMap((value, index): Question[] => {
            const item = record(value);
            if (typeof item?.question !== "string") return [];
            const options = Array.isArray(item.options) ? item.options.flatMap(value => {
                const option = record(value);
                return typeof option?.label === "string"
                    ? [{ label: option.label, description: typeof option.description === "string" ? option.description : undefined }] : [];
            }) : undefined;
            return [{ id: String(index), text: item.question, options,
                header: typeof item.header === "string" ? item.header : undefined, multiSelect: item.multiSelect === true }];
        }) : [];
        const answers = await turn.ask(questions);
        const updated = Object.fromEntries(questions.flatMap(question =>
            answers[question.id]?.length ? [[question.text, question.multiSelect
                ? answers[question.id].join(", ") : answers[question.id][0]]] : []));
        return Object.keys(updated).length
            ? { behavior: "allow", updatedInput: { ...input, answers: updated }, toolUseID }
            : { behavior: "deny", message: "No answer was provided.", toolUseID };
    }
}

async function planLimits(messages: Query): Promise<UsageLimit[]> {
    const { rate_limits: plan } = await messages.usage_EXPERIMENTAL_MAY_CHANGE_DO_NOT_RELY_ON_THIS_API_YET({ skipBehaviors: true });
    if (!plan) return [];
    // Paid usage goes on where the plan ends.
    const ends = plan.extra_usage?.is_enabled !== true;
    const limit = (windowMinutes: number, window?: { utilization: number | null; resets_at: string | null } | null, model?: string): UsageLimit[] =>
        typeof window?.utilization !== "number" ? [] : [{ windowMinutes, model, usedPercent: window.utilization,
            resetsAt: window.resets_at ?? undefined, isReached: ends && window.utilization >= 100 }];
    return [
        ...limit(5 * 60, plan.five_hour), ...limit(week, plan.seven_day),
        ...limit(week, plan.seven_day_opus, "Opus"), ...limit(week, plan.seven_day_sonnet, "Sonnet"),
        ...(plan.model_scoped ?? []).flatMap(window => limit(week, window, window.display_name)),
    ];
}

// Only a CLI that was started for full access can switch to it. Any other asks for each call, and Beutl allows them all.
function permissionMode(mode: PermissionMode, canBypass: boolean): NonNullable<Options["permissionMode"]> {
    switch (mode) {
        case "fullAccess": return canBypass ? "bypassPermissions" : "default";
        case "auto": return "auto";
        case "autoAcceptEdits": return "acceptEdits";
        default: return "default";
    }
}

function effortLevel(effort?: string): Options["effort"] {
    return effort === "low" || effort === "medium" || effort === "high" || effort === "xhigh" || effort === "max" ? effort : undefined;
}

function suggestions(commands: Awaited<ReturnType<Query["supportedCommands"]>>, names: string[] = [], skills: string[] = []): ComposerSuggestion[] {
    const entries = new Map<string, ComposerSuggestion>();
    for (const name of names) entries.set(name, { name, kind: "command", source: "claude" });
    for (const name of skills) entries.set(name, { name, kind: "skill", source: "claude" });
    for (const { name, description, argumentHint, builtin, aliases } of commands ?? []) {
        for (const key of [name, ...(aliases ?? [])]) {
            const existing = entries.get(key);
            if (!key || (key !== name && existing?.description) || (!builtin && existing?.kind === "command" && existing.description)) continue;
            entries.set(key, { name: key, description, argumentHint, kind: builtin ? "command" : "skill", source: "claude" });
        }
    }
    return [...entries.values()];
}
