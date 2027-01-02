import { CodexEvents, type ActiveCodexTurn } from "./codexEvents.js";
import { CodexRpc, CodexRpcError, type CodexElicitation, type CodexInput, type CodexNotification, type CodexRateLimits, type CodexRequest, type CodexSkill, type CodexThread, type CodexTurn } from "./codexProtocol.js";
import { ProviderProcess } from "./process.js";
import { type Adapter, type AdapterHost, type CompactionResult, type ComposerSuggestion, type Decision, type McpSpec, type ModelDescriptor, type Permission, type PermissionMode, type SessionPoint, type Turn, type TurnRequest, type TurnResult, type UsageLimit, CLIENT_INFO, formatPrompt, isAllowed, isoTime, runForAnswer, withTimeout } from "./protocol.js";

function tomlString(value: string): string {
    return JSON.stringify(value).replace(/\x7f/g, "\\u007f");
}

function tomlKey(value: string): string {
    return /^[A-Za-z0-9_-]+$/.test(value) ? value : tomlString(value);
}

function tomlTable(values: Record<string, string>): string {
    return "{ " + Object.entries(values).map(([key, value]) => tomlKey(key) + " = " + tomlString(value)).join(", ") + " }";
}

function buildMcpServerConfig(server: McpSpec, approvalMode: string): string {
    const fields = [
        "default_tools_approval_mode = " + tomlString(approvalMode),
        "command = " + tomlString(server.command),
        "args = [" + (server.args ?? []).map(tomlString).join(", ") + "]",
    ];
    if (server.env) fields.push("env = " + tomlTable(server.env));
    return "mcp_servers." + tomlKey(server.name) + "={ " + fields.join(", ") + " }";
}

function approval(decision: Decision, choices?: unknown[] | null): "accept" | "acceptForSession" | "decline" | "cancel" {
    let answer: ReturnType<typeof approval> = decision === "allowAlways" ? "acceptForSession" : decision === "allowOnce" ? "accept" : "decline";
    if (choices && !choices.includes(answer))
        answer = answer === "acceptForSession" && choices.includes("accept") ? "accept" : "cancel";
    return answer;
}

function approvalOptions(choices?: unknown[] | null): Permission["options"] {
    if (!choices) return undefined;
    const options: NonNullable<Permission["options"]> = [];
    if (choices.includes("accept")) options.push({ decision: "allowOnce", label: "Accept" });
    if (choices.includes("acceptForSession")) options.push({ decision: "allowAlways", label: "Accept for session" });
    options.push({ decision: "rejectOnce", label: "Decline" });
    return options;
}

// Codex asks whether an MCP tool may run through an elicitation that it marks, with nothing to fill in.
function isToolApproval({ mode, _meta, requestedSchema }: CodexElicitation): boolean {
    return mode === "form" && _meta?.codex_approval_kind === "mcp_tool_call"
        && Object.keys(requestedSchema?.properties ?? {}).length === 0;
}

function text(value: unknown): string | undefined {
    return typeof value === "string" && value ? value : undefined;
}

function parentOf({ parentThreadId, source }: CodexThread): string | undefined {
    if (parentThreadId) return parentThreadId;
    const agent = typeof source === "object" && source ? source.subagent ?? source.subAgent : undefined;
    return typeof agent === "object" ? agent?.thread_spawn?.parent_thread_id : undefined;
}

function planLimits({ limitName, primary, secondary, credits }: CodexRateLimits): UsageLimit[] {
    // Credits go on where the plan ends.
    const ends = !credits?.hasCredits && !credits?.unlimited;
    return [primary, secondary].flatMap(window => window ? [{ usedPercent: window.usedPercent, model: limitName ?? undefined,
        windowMinutes: window.windowDurationMins ?? undefined, resetsAt: isoTime(window.resetsAt), isReached: ends && window.usedPercent >= 100 }] : []);
}

export class CodexAdapter implements Adapter {
    private process?: ProviderProcess;
    private rpc?: CodexRpc;
    private threadId?: string;
    // The threads of subagents, which may go on in later turns.
    private readonly subagents = new Set<string>();
    private lastTurnId?: string;
    private forksAtTurn = true;
    private model?: string;
    private active?: ActiveCodexTurn;
    private skills?: Promise<CodexSkill[]>;
    private mode: PermissionMode;
    private readonly events = new CodexEvents();
    private summary?: Promise<string | undefined>;

    constructor(private readonly host: AdapterHost) {
        this.mode = host.options.permissionMode;
    }

    get lastPoint(): SessionPoint | undefined {
        return this.threadId && this.lastTurnId ? { sessionId: this.threadId, entryId: this.lastTurnId } : undefined;
    }

    async open(): Promise<void> {
        const options = this.host.options;
        const rpc = await this.startServer();
        this.summary = this.chooseSummary(rpc);
        const policy = this.policy();
        const params = { cwd: options.workingDirectory, model: options.model, sandbox: policy.sandbox, approvalPolicy: policy.approvalPolicy };
        // An older one ignores where to branch off, and would go on with the turns that were taken out. Beutl takes this for a
        // session that is gone.
        if (!options.externalSessionId && options.forkFrom && !this.forksAtTurn)
            throw new Error("Turn not found: Codex branches off at a turn from version 0.143 on.");
        const response = options.externalSessionId
            ? await rpc.request("thread/resume", { ...params, threadId: options.externalSessionId, excludeTurns: true })
            : options.forkFrom
                ? await rpc.request("thread/fork", { ...params, threadId: options.forkFrom.sessionId,
                    lastTurnId: options.forkFrom.entryId, excludeTurns: true })
                : await rpc.request("thread/start", params);
        this.threadId = response.thread.id;
        this.model = response.model ?? options.model;
        this.host.saveSessionId(this.threadId);
    }

    async listModels(providerId: string): Promise<ModelDescriptor[]> {
        const rpc = await this.startServer();
        const models: ModelDescriptor[] = [];
        const seen = new Set<string>();
        let cursor: string | undefined;
        for (let page = 0; page < 10; page++) {
            const response = await rpc.request("model/list", { cursor, includeHidden: false });
            for (const model of response.data) {
                const id = model.model || model.id;
                if (!id || seen.has(id)) continue;
                seen.add(id);
                const displayName = (model.displayName || id).replace(/^(GPT[- ][\d.]+)-([A-Z])/i, "$1 $2");
                models.push({
                    id, providerId, displayName,
                    shortName: displayName.replace(/^GPT[- ]/i, ""),
                    reasoningEfforts: (model.supportedReasoningEfforts ?? []).map(option => option.reasoningEffort),
                    defaultReasoningEffort: model.defaultReasoningEffort,
                    isSecondary: models.length >= 4,
                    isProviderDefault: model.isDefault,
                    contextWindowTokens: model.contextWindow ?? undefined,
                });
            }
            if (!response.nextCursor || response.nextCursor === cursor || models.length >= 100)
                break;
            cursor = response.nextCursor;
        }
        return models;
    }

    async listSuggestions(): Promise<ComposerSuggestion[]> {
        const rpc = this.rpc ?? await this.startServer();
        return (await this.listSkills(rpc)).map(skill => ({
            name: skill.name, description: skill.shortDescription || skill.description, kind: "skill", source: skill.scope || "codex",
        }));
    }

    get isRunning(): boolean {
        return this.rpc !== undefined;
    }

    async readLimits(): Promise<UsageLimit[]> {
        const rpc = this.rpc ?? await this.startServer();
        try {
            const { rateLimits, rateLimitsByLimitId } = await rpc.request("account/rateLimits/read", undefined);
            const plans = Object.values(rateLimitsByLimitId ?? {});
            return (plans.length ? plans : [rateLimits]).flatMap(planLimits);
        } catch (error) {
            // An invalid request without a sign-in that has a plan.
            if (error instanceof CodexRpcError && error.code === -32600) return [];
            throw error;
        }
    }

    async answer(prompt: string, instructions: string): Promise<string> {
        const { workingDirectory: cwd, model } = this.host.options;
        const rpc = await this.startServer();
        const smallModel = await this.findSmallModel(rpc);
        // An older one takes no notice of what it does not know, and still can only read.
        const { thread } = await rpc.request("thread/start", {
            cwd, model: smallModel ?? model, sandbox: "read-only", approvalPolicy: "never", ephemeral: true, isolatedDynamicTools: true,
            dynamicTools: [], environments: [], baseInstructions: "", developerInstructions: instructions,
        });
        this.threadId = thread.id;
        return await runForAnswer(prompt, turn => this.runCore(turn, () => rpc.request("turn/start", {
            threadId: thread.id, input: [{ type: "text", text: turn.prompt, text_elements: [] }],
            effort: smallModel && "low", summary: "none",
        })));
    }

    // The list says of no model how large it is, and names those that only a sign-in with ChatGPT is sure to reach.
    private async findSmallModel(rpc: CodexRpc): Promise<string | undefined> {
        const [{ config }, { account }, { data }] = await Promise.all([
            rpc.request("config/read", { cwd: this.host.options.workingDirectory }),
            rpc.request("account/read", { refreshToken: false }), rpc.request("model/list", { includeHidden: false }),
        ]);
        return account?.type === "chatgpt" && (config.model_provider ?? "openai") === "openai"
            ? data.find(({ model }) => /-(luna|mini|nano)\b/.test(model))?.model : undefined;
    }

    private listSkills(rpc: CodexRpc): Promise<CodexSkill[]> {
        return this.skills ??= withTimeout(rpc.request("skills/list", { cwds: [this.host.options.workingDirectory] }),
            3000, "Codex did not report its skills.").then(response =>
            response.data.flatMap(entry => entry.skills).filter(skill => skill.enabled !== false)).catch(() => []);
    }

    private async createInput(turn: Turn, rpc: CodexRpc): Promise<CodexInput[]> {
        const input: CodexInput[] = [{ type: "text", text: turn.prompt, text_elements: [] }];
        const names = new Set(Array.from(turn.request.text.matchAll(/(?:^|\s)[/$]([\p{L}\p{N}_.:-]+)(?=\s|$)/gu),
            match => match[1].toLowerCase()));
        for (const skill of turn.request.bundledSkills ?? []) names.delete(skill.name.toLowerCase());
        if (names.size) {
            for (const skill of await this.listSkills(rpc)) {
                if (skill.path && names.delete(skill.name.toLowerCase()))
                    input.push({ type: "skill", name: skill.name, path: skill.path });
            }
        }
        return input;
    }

    private buildServerArgs(): string[] {
        const options = this.host.options;
        const args = [...(options.arguments ?? []), "app-server", "--listen", "stdio://"];
        const approvalMode = this.mode === "fullAccess" || this.mode === "auto" ? "approve" : "prompt";
        for (const server of options.mcpServers) {
            args.push("-c", buildMcpServerConfig(server, approvalMode));
        }
        return args;
    }

    private async startServer(): Promise<CodexRpc> {
        const options = this.host.options;
        const env: Record<string, string | undefined> = { ...process.env, ...options.environment };
        const args = this.buildServerArgs();
        const child = this.process = new ProviderProcess(this.host, options.executablePath, args, options.workingDirectory, env);
        const rpc = this.rpc = new CodexRpc(child, event => {
            this.trackSubagents(event);
            this.events.notify(event, {
                threadId: this.threadId,
                defaultModel: this.host.options.model ?? this.model,
                active: this.active,
            });
        }, request => this.request(request), message => {
            this.active?.finished.reject(new Error(message));
            this.host.disconnected(message);
        });
        const { userAgent } = await rpc.request("initialize", {
            clientInfo: CLIENT_INFO,
            capabilities: { experimentalApi: true, requestAttestation: false },
        });
        rpc.initialized();
        // Such as "beutl/0.179.0 (Mac OS 27.2.1; arm64)".
        const minor = /^[^/]*\/0\.(\d+)\./.exec(userAgent ?? "")?.[1];
        this.forksAtTurn = minor === undefined || Number(minor) >= 143;
        return rpc;
    }

    async run(turn: Turn): Promise<TurnResult> {
        const { rpc, threadId } = this;
        if (!rpc || !threadId) throw new Error("Codex thread is closed.");
        const { approvalPolicy, sandboxPolicy } = this.policy();
        const result = await this.runCore(turn, async () => {
            const [input, summary] = await Promise.all([this.createInput(turn, rpc), this.summary]);
            turn.signal.throwIfAborted();
            return rpc.request("turn/start", {
                threadId,
                cwd: this.host.options.workingDirectory,
                input,
                model: this.host.options.model,
                effort: this.host.options.reasoningEffort,
                summary,
                approvalPolicy,
                sandboxPolicy,
            });
        });
        // The thread keeps what it was last told, so leaving the summary out would not end it.
        if (result.status === "failed" && /reasoning.summar/i.test(result.error ?? "")) this.summary = Promise.resolve("none");
        const published = this.publishLimits();
        // Beutl then knows when the limit resets as it tells of the failure.
        if (result.status === "failed" && result.isUsageLimit) await published;
        return result;
    }

    // Current models say nothing of what they think about unless they are asked to. A setting of the user's own comes first. An
    // API key can be refused a summary, and the turn with it, until its organization is verified.
    private async chooseSummary(rpc: CodexRpc): Promise<string | undefined> {
        try {
            const [{ config }, { account }] = await withTimeout(Promise.all([
                rpc.request("config/read", { cwd: this.host.options.workingDirectory }), rpc.request("account/read", { refreshToken: false }),
            ]), 3000, "Codex did not report its settings.");
            return config.model_reasoning_summary ?? (account?.type === "chatgpt" ? "auto" : undefined);
        } catch {
            return undefined;
        }
    }

    private async publishLimits(): Promise<void> {
        const limits = await withTimeout(this.readLimits(), 5000, "").catch(() => []);
        if (limits.length) this.host.publishLimits(limits);
    }

    async compact(turn: Turn): Promise<CompactionResult> {
        const { rpc, threadId } = this;
        if (!rpc || !threadId) throw new Error("Codex thread is closed.");
        try {
            return await this.runCore(turn, async () => {
                turn.signal.throwIfAborted();
                await rpc.request("thread/compact/start", { threadId });
                // The RPC acknowledges the command; turn notifications identify its execution.
                return undefined;
            });
        } catch (error) {
            if (error instanceof CodexRpcError && (error.code === -32601
                || /\b(?:(?:unknown|unsupported|unrecognized) (?:method|variant)|method not found)\b/i.test(error.message)))
                return { status: "unsupported" };
            throw error;
        }
    }

    private async runCore(turn: Turn, start: () => Promise<{ turn: CodexTurn } | undefined>): Promise<TurnResult> {
        const active: ActiveCodexTurn = this.active = { turn, started: Promise.resolve().then(start), finished: Promise.withResolvers<TurnResult>(),
            childThreads: new Map(), collabParents: new Map(), startedCollab: new Set(), reasoned: new Set() };
        try {
            const identify = active.started.then(response => { active.externalId ??= response?.turn.id; });
            const [, result] = await Promise.all([identify, active.finished.promise]);
            return result;
        } finally {
            this.lastTurnId = active.externalId ?? this.lastTurnId;
            this.active = undefined;
        }
    }

    async steer(turn: Turn, request: TurnRequest): Promise<boolean> {
        const { rpc, threadId, active } = this;
        if (!rpc || !threadId || active?.turn !== turn) return false;
        try {
            const expectedTurnId = active.externalId ?? (await active.started)?.turn.id;
            if (!expectedTurnId || this.active !== active || turn.signal.aborted) return false;
            await withTimeout(rpc.request("turn/steer", {
                threadId, expectedTurnId, input: [{ type: "text", text: formatPrompt(request), text_elements: [] }],
            }), 4000, "Codex did not acknowledge the steer request.");
            return true;
        } catch (error) {
            if (this.active !== active || turn.signal.aborted) return false;
            throw error;
        }
    }

    async cancel(): Promise<boolean> {
        const active = this.active;
        if (!this.rpc || !this.threadId || !active) return false;
        const turnId = active.externalId ?? (await active.started)?.turn.id ?? active.externalId;
        if (turnId) await this.rpc.request("turn/interrupt", { threadId: this.threadId, turnId });
        return false;
    }

    async close(): Promise<void> {
        await this.process?.stop();
    }

    async setMode(mode: PermissionMode): Promise<void> {
        this.mode = mode;
    }

    private policy() {
        if (this.mode === "fullAccess")
            return { approvalPolicy: "never", sandbox: "danger-full-access", sandboxPolicy: { type: "dangerFullAccess" } } as const;
        return {
            approvalPolicy: "on-request",
            sandbox: "workspace-write",
            sandboxPolicy: {
                type: "workspaceWrite",
                writableRoots: [],
                networkAccess: false,
                excludeTmpdirEnvVar: true,
                excludeSlashTmp: true,
            },
        } as const;
    }

    private owns(threadId: string | undefined): boolean {
        return !!threadId && (threadId === this.threadId || this.subagents.has(threadId));
    }

    private trackSubagents(notification: CodexNotification): void {
        if (notification.method === "thread/started") {
            const thread = notification.params?.thread;
            if (thread?.id && thread.id !== this.threadId && this.owns(parentOf(thread))) this.subagents.add(thread.id);
            return;
        }
        const params = notification.params;
        if (!params || !("item" in params) || !params.item || !this.owns(params.threadId)) return;
        const { item } = params;
        // Other calls and activities can name the parent of the thread that made them.
        const spawned = item.type === "collabAgentToolCall" && item.tool === "spawnAgent" ? item.receiverThreadIds ?? []
            : item.type === "subAgentActivity" && item.kind === "started" ? [item.agentThreadId] : [];
        for (const id of spawned) if (id && id !== this.threadId) this.subagents.add(id);
    }

    // A subagent can ask before it was announced, and one of a resumed session is not announced again.
    private async isSubagent(threadId: string, signal: AbortSignal): Promise<boolean> {
        if (this.subagents.has(threadId)) return true;
        const rpc = this.rpc;
        if (!rpc || !this.threadId) return false;
        const lineage = new Set<string>();
        const find = async () => {
            let id: string | undefined = threadId;
            while (id && !lineage.has(id)) {
                if (this.owns(id)) {
                    for (const found of lineage) this.subagents.add(found);
                    return true;
                }
                lineage.add(id);
                const { thread }: { thread: CodexThread } = await rpc.request("thread/read", { threadId: id, includeTurns: false });
                id = thread ? parentOf(thread) : undefined;
            }
            return false;
        };
        return await withTimeout(find(), 3000, "Codex did not tell whose thread asks.", signal).catch(() => false);
    }

    private async request({ method, params }: CodexRequest): Promise<unknown> {
        const active = this.active;
        let turn = active && params?.threadId === this.threadId
            && (!active.externalId || params.turnId === active.externalId) ? active.turn : undefined;
        const asksApproval = method === "mcpServer/elicitation/request" ? isToolApproval(params)
            : method === "item/commandExecution/requestApproval" || method === "item/fileChange/requestApproval"
                || method === "item/permissions/requestApproval";
        // A subagent has turns of its own, so its turnId is never that of the active turn.
        if (asksApproval && active && params?.threadId && params.threadId !== this.threadId
            && await this.isSubagent(params.threadId, active.turn.signal) && this.active === active)
            turn = active.turn;
        switch (method) {
            case "mcpServer/elicitation/request": {
                if (!isToolApproval(params)) break;
                const asking = turn ?? (params.turnId == null && params.threadId === this.threadId ? active?.turn : undefined);
                const meta = params._meta!;
                // "always" would write to the user's Codex settings, so only the session is offered.
                const forSession = meta.persist === "session" || (Array.isArray(meta.persist) && meta.persist.includes("session"));
                const decision = asking ? await asking.permission({
                    toolName: text(meta.tool_name) ?? text(meta.tool_title) ?? params.serverName,
                    mcpServerName: this.host.options.mcpServers.find(server => server.name === params.serverName)?.name,
                    description: params.message || undefined,
                    options: approvalOptions(forSession ? ["accept", "acceptForSession"] : ["accept"]),
                }) : "rejectOnce";
                if (asking?.signal.aborted) return { action: "cancel", content: null, _meta: null };
                if (!isAllowed(decision)) return { action: "decline", content: null, _meta: null };
                return { action: "accept", content: {}, _meta: forSession && decision === "allowAlways" ? { persist: "session" } : null };
            }
            case "item/commandExecution/requestApproval": {
                const decision = turn ? await turn.permission({
                    toolName: "Codex command", description: params.command ?? params.reason ?? undefined,
                    options: approvalOptions(params.availableDecisions),
                }) : "rejectOnce";
                return { decision: turn?.signal.aborted ? "cancel" : approval(decision, params.availableDecisions) };
            }
            case "item/fileChange/requestApproval": {
                if (this.mode === "autoAcceptEdits")
                    // The turn may have been stopped while the subagent was looked up.
                    return { decision: this.active === active && active?.turn.signal.aborted ? "cancel" : "accept" };
                const decision = turn ? await turn.permission({ toolName: "Codex file change", description: params.reason ?? undefined }) : "rejectOnce";
                return { decision: turn?.signal.aborted ? "cancel" : approval(decision) };
            }
            case "item/permissions/requestApproval": {
                const decision = turn ? await turn.permission({ toolName: "Codex permissions", description: params.reason ?? undefined }) : "rejectOnce";
                const granted = !turn?.signal.aborted && isAllowed(decision);
                return { permissions: granted ? params.permissions : {}, scope: granted && decision === "allowAlways" ? "session" : "turn" };
            }
            case "item/tool/requestUserInput": {
                const answers = turn ? await turn.ask(params.questions.map(question => ({
                    id: question.id, text: question.question, header: question.header, isSecret: question.isSecret,
                    isOther: question.isOther, options: question.options ?? undefined,
                }))) : {};
                return { answers: Object.fromEntries(Object.entries(answers).map(([id, answers]) => [id, { answers }])) };
            }
        }
        throw new CodexRpcError(-32601, "Unsupported Codex app-server request: " + method);
    }
}
