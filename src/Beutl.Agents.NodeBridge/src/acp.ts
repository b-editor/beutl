import {
    client, methods, ndJsonStream, PROTOCOL_VERSION,
    type CancelNotification, type ClientContext, type CloseSessionRequest, type DeleteSessionRequest, type InitializeRequest,
    type LoadSessionRequest, type NewSessionRequest, type PromptRequest, type SetSessionConfigOptionRequest, type SetSessionModeRequest,
    type McpServer, type PermissionOptionKind, type RequestPermissionRequest, type RequestPermissionResponse,
    type SessionConfigOption, type SessionConfigSelectOption, type SessionNotification, type SessionModeState,
    type SessionOptionsRequest, type SessionOptionsResponse, type StateUpdate, type SubagentUpdate, type ToolCallStatus,
    type ToolCallUpdate,
} from "@agentclientprotocol/sdk";
import { Readable, Writable } from "node:stream";
import { ProviderProcess } from "./process.js";
import { type Adapter, type AdapterHost, type ComposerSuggestion, type Decision, type ModelDescriptor, type PermissionMode, type TimelineEvent, type Turn, type TurnResult, CLIENT_INFO, contentOutputs, findMcpServerName, planStatus, record, runForAnswer, withTimeout } from "./protocol.js";

const decisions: Record<PermissionOptionKind, Decision> = {
    allow_once: "allowOnce", allow_always: "allowAlways", reject_once: "rejectOnce", reject_always: "rejectAlways",
};

// Older agents include per-turn usage on the prompt response.
interface AcpUsage {
    inputTokens: number;
    outputTokens: number;
    cachedReadTokens?: number | null;
}

interface LegacyModels {
    currentModelId: string;
    availableModels: { modelId: string; name: string }[];
}

type ConfigSelect = Extract<SessionConfigOption, { type: "select" }>;
type RowEvent = Extract<TimelineEvent, { toolCallId: string }>;

function values(option?: ConfigSelect): SessionConfigSelectOption[] {
    return option?.options.flatMap(item => "options" in item ? item.options : [item]) ?? [];
}

function configOption(options: readonly SessionConfigOption[] | null | undefined, category: string): ConfigSelect | undefined {
    return options?.find(option => option.type === "select" && option.category === category) as ConfigSelect | undefined;
}

interface MessageBuffer {
    message: string;
    messageId?: string;
}

// A child session, which lasts as long as its parent's and has its row in one turn at a time.
interface ChildSession extends MessageBuffer {
    readonly id: string;
    readonly rowId: string;
    // The session whose subagent_update announced it. Only a call of that session can have started it.
    announcedBy?: string;
    // The turn that holds its row, and the call that the row is under once one is known.
    turnId?: string;
    startedBy?: string;
    // The row as the timeline was last told of it.
    shown?: { parentToolCallId?: string; title?: string; description?: string };
    // Preserve explicit clears as empty strings on the timeline. Only undefined allows metadata fallback.
    title?: string;
    description?: string;
    state?: StateUpdate;
    // It went idle, and has been given no work since.
    ended: boolean;
    // Its calls, by their IDs on the timeline. They outlast the turn while it works.
    readonly tools: Map<string, ToolCallUpdate>;
}

function childRowId(id: string): string {
    return "subagent:" + id;
}

// The ID on the timeline of a child's call, which no call of another session shares.
function childToolId(child: ChildSession, toolCallId: string): string {
    return "child-tool:" + JSON.stringify([child.rowId, toolCallId]);
}

function sessionReferences(tool: ToolCallUpdate): string[] {
    return tool.content?.flatMap(item => item.type === "session" && typeof item.sessionId === "string" && item.sessionId.length
        ? [item.sessionId] : []) ?? [];
}

export class AcpAdapter implements Adapter {
    private process?: ProviderProcess;
    private connection?: ClientContext;
    private connectionSignal?: AbortSignal;
    private sessionId?: string;
    private modes?: SessionModeState | null;
    private configOptions: SessionConfigOption[] = [];
    private legacyModels?: LegacyModels | null;
    private initialModel?: string;
    private configuredModel?: string;
    private configuredEffort?: string;
    private readonly effortDefaults = new Map<string | undefined, string>();
    private canLoadSession = false;
    private canPreviewOptions = false;
    private canCloseSession = false;
    private canDeleteSession = false;
    private active?: Turn;
    // The running turn, or else the last one, which takes what comes between turns.
    private lastTurnId?: string;
    private readonly root: MessageBuffer = { message: "" };
    private readonly children = new Map<string, ChildSession>();
    // By child, the first call of each session to refer to it in the turn, since the child last went idle.
    private readonly references = new Map<string, Map<string, { turnId: string; toolCallId: string }>>();
    private readonly tools = new Map<string, ToolCallUpdate>();
    // The rows of children and of their calls, by turn and ID: what to end one by, or null once it has ended.
    private readonly childRows = new Map<string, { turnId: string; toolCallId: string; parentToolCallId?: string } | null>();
    // The session has closed or its agent is gone, after which nothing more of the children is taken.
    private sessionOver = false;
    private suggestions?: ComposerSuggestion[];
    private earlySuggestions?: { sessionId: string; suggestions: ComposerSuggestion[] };
    private readonly commandsReceived = Promise.withResolvers<void>();

    constructor(private readonly host: AdapterHost) {}

    async open(): Promise<void> {
        await this.startSession(await this.initialize());
    }

    async openForModelDiscovery(): Promise<void> {
        const connection = await this.initialize();
        if (this.canPreviewOptions) {
            const request: SessionOptionsRequest = { cwd: this.host.options.workingDirectory };
            try {
                const preview = await connection.request(methods.agent.session.options, request);
                if (values(configOption(preview.configOptions, "model")).length > 0) {
                    this.applyInitialOptions(preview);
                    return;
                }
            } catch (error) {
                if (this.connectionSignal?.aborted) throw error;
            }
        }
        await this.startSession(connection);
    }

    private async initialize(): Promise<ClientContext> {
        const options = this.host.options;
        const child = this.process = new ProviderProcess(this.host, options.executablePath, options.arguments ?? []);
        // The children's rows end once the agent is gone, before its turn fails, which would end them as failed.
        void child.closed.then(message => {
            this.endChildren();
            this.host.disconnected(message);
        });
        const stream = ndJsonStream(Writable.toWeb(child.child.stdin), Readable.toWeb(child.child.stdout) as ReadableStream<Uint8Array>);
        const clientConnection = client({ name: CLIENT_INFO.name })
            .onRequest(methods.client.session.requestPermission, ({ params }) => this.permission(params))
            .onNotification(methods.client.session.update, ({ params }) => this.update(params))
            .connect(stream);
        this.connectionSignal = clientConnection.signal;
        // The connection can close before the process is seen to exit, which fails the turn just the same.
        this.connectionSignal.addEventListener("abort", () => this.endChildren(), { once: true });
        const connection = this.connection = clientConnection.agent;
        const initialize: InitializeRequest = {
            protocolVersion: PROTOCOL_VERSION,
            clientInfo: CLIENT_INFO,
            clientCapabilities: { plan: {}, subagents: {} },
        };
        const initialized = await Promise.race([
            connection.request(methods.agent.initialize, initialize),
            child.closed.then(message => { throw new Error(message); }),
        ]);
        if (initialized.protocolVersion !== PROTOCOL_VERSION)
            throw new Error("Unsupported ACP protocol version " + initialized.protocolVersion + ".");
        this.canLoadSession = Boolean(initialized.agentCapabilities?.loadSession);
        this.canPreviewOptions = Boolean(initialized.agentCapabilities?.sessionCapabilities?.options);
        this.canCloseSession = !!initialized.agentCapabilities?.sessionCapabilities?.close;
        this.canDeleteSession = !!initialized.agentCapabilities?.sessionCapabilities?.delete;
        return connection;
    }

    private async startSession(connection: ClientContext): Promise<void> {
        const options = this.host.options;
        const mcpServers = this.buildMcpServers();
        const request: NewSessionRequest = { cwd: options.workingDirectory, mcpServers };
        let session;
        if (options.externalSessionId && this.canLoadSession) {
            this.sessionId = options.externalSessionId;
            const load: LoadSessionRequest = { ...request, sessionId: this.sessionId };
            session = await connection.request(methods.agent.session.load, load);
        } else {
            session = await connection.request(methods.agent.session.new, request);
            this.sessionId = session.sessionId;
        }
        if (this.earlySuggestions?.sessionId === this.sessionId)
            this.setSuggestions(this.earlySuggestions.suggestions);
        this.earlySuggestions = undefined;
        this.applyInitialOptions(session, (session as { models?: LegacyModels }).models);
        this.host.saveSessionId(this.canLoadSession ? this.sessionId : undefined);
        await this.setMode(options.permissionMode);
    }

    private applyInitialOptions(session: SessionOptionsResponse, legacyModels?: LegacyModels): void {
        this.modes = session.modes;
        this.configOptions = session.configOptions ?? [];
        this.legacyModels = legacyModels;
        this.initialModel = this.config("model")?.currentValue ?? this.legacyModels?.currentModelId;
        this.rememberEffortDefault(this.initialModel);
    }

    listModels(providerId: string): ModelDescriptor[] {
        const effort = this.config("thought_level");
        const model = this.config("model");
        const models: { value: string; name: string }[] = model ? values(model)
            : (this.legacyModels?.availableModels ?? []).map(item => ({ value: item.modelId, name: item.name }));
        return models.map((item, index) => ({
            id: item.value,
            displayName: item.name,
            shortName: item.name,
            providerId,
            reasoningEfforts: values(effort).map(level => level.value),
            defaultReasoningEffort: this.effortDefaults.get(item.value),
            isProviderDefault: item.value === this.initialModel,
            isSecondary: index >= 4,
        }));
    }

    async listSuggestions(): Promise<ComposerSuggestion[]> {
        if (!this.suggestions)
            await withTimeout(this.commandsReceived.promise, 1250, "ACP did not report any commands.").catch(() => {});
        return this.suggestions ?? [];
    }

    private setSuggestions(suggestions: ComposerSuggestion[]): void {
        this.suggestions = suggestions;
        this.commandsReceived.resolve();
        this.host.publishSuggestions(suggestions);
    }

    async setModel(model?: string, effort?: string): Promise<void> {
        const { connection, sessionId } = this;
        if (!connection || !sessionId || (model === this.configuredModel && effort === this.configuredEffort)) return;
        const selector = this.config("model");
        const id = model ?? this.initialModel;
        if (id && selector) {
            await this.setConfig(selector, id);
        } else if (id && id !== this.legacyModels?.currentModelId) {
            // Older ACP agents exposed this experimental request before configOptions.
            await connection.request("session/set_model", { sessionId, modelId: id });
            if (this.legacyModels) this.legacyModels.currentModelId = id;
        }

        const effortSelector = this.config("thought_level");
        if (effort && !effortSelector) throw new Error("This ACP session does not expose a reasoning effort setting.");
        this.rememberEffortDefault(id);
        const level = effort ?? this.effortDefaults.get(id);
        if (effortSelector && level !== undefined)
            await this.setConfig(effortSelector, level);
        this.configuredModel = model;
        this.configuredEffort = effort;
    }

    private rememberEffortDefault(model?: string): void {
        const effort = this.config("thought_level")?.currentValue;
        if (effort !== undefined && !this.effortDefaults.has(model))
            this.effortDefaults.set(model, effort);
    }

    private config(category: string): ConfigSelect | undefined {
        return configOption(this.configOptions, category);
    }

    private async setConfig(option: ConfigSelect, value: string): Promise<void> {
        if (option.currentValue === value || !this.connection || !this.sessionId) return;
        const request: SetSessionConfigOptionRequest = { sessionId: this.sessionId, configId: option.id, value };
        const response = await this.connection.request(methods.agent.session.setConfigOption, request);
        this.configOptions = response.configOptions;
    }

    async run(turn: Turn): Promise<TurnResult> {
        if (!this.connection || !this.sessionId) throw new Error("ACP session is closed.");
        this.active = turn;
        this.lastTurnId = turn.request.turnId;
        this.tools.clear();
        // A call can hold only a row of its own turn.
        this.references.clear();
        for (const child of this.children.values()) {
            if (child.ended) child.tools.clear();
        }
        // A turn that fails or is cancelled ends its rows on the screen, which leaves none of them to the session's end.
        let endsItsRows = true;
        try {
            const request: PromptRequest = {
                sessionId: this.sessionId,
                prompt: [{ type: "text", text: turn.prompt }],
            };
            const result = await this.connection.request(methods.agent.session.prompt, request);
            endsItsRows = result.stopReason === "cancelled";
            const { usage } = result as { usage?: AcpUsage | null };
            if (result.stopReason !== "cancelled") {
                turn.reportUsage({
                    inputTokens: usage?.inputTokens, outputTokens: usage?.outputTokens,
                    cachedInputTokens: usage?.cachedReadTokens ?? undefined,
                    model: this.config("model")?.currentValue ?? this.legacyModels?.currentModelId ?? this.configuredModel,
                });
                if (usage && turn.contextUsage)
                    turn.reportContextUsage({ ...turn.contextUsage, inputTokens: usage.inputTokens,
                        outputTokens: usage.outputTokens, cachedInputTokens: usage.cachedReadTokens ?? undefined });
            }
            return { status: result.stopReason === "cancelled" ? "cancelled" : "completed" };
        } finally {
            if (endsItsRows) this.forgetRows(turn.request.turnId);
            this.completeMessage(turn.request.turnId, this.root);
            // A child that goes on after the turn can still add to its message.
            for (const child of this.children.values()) {
                if (child.ended) this.completeMessage(child.turnId, child, child.rowId);
            }
            this.active = undefined;
        }
    }

    // An agent has no instructions to replace, and does not tell which of its models is a small one.
    async answer(prompt: string, instructions: string): Promise<string> {
        const { connection, sessionId } = this;
        if (!connection || !sessionId) throw new Error("ACP session is closed.");
        try {
            await this.setModel(this.host.options.model);
            return await runForAnswer(instructions + "\n\n" + prompt, turn => this.run(turn));
        } finally {
            if (this.canDeleteSession) {
                const request: DeleteSessionRequest = { sessionId };
                await withTimeout(connection.request(methods.agent.session.delete, request), 750, "ACP session was not deleted.").catch(() => {});
            }
        }
    }

    async steer(): Promise<boolean> {
        return false;
    }

    async cancel(): Promise<boolean> {
        if (this.sessionId) {
            const notification: CancelNotification = { sessionId: this.sessionId };
            await this.connection?.notify(methods.agent.session.cancel, notification);
        }
        return false;
    }

    async setMode(mode: PermissionMode): Promise<void> {
        const id = this.host.options.permissionModes?.[mode];
        const selector = this.config("mode");
        if (id && selector) {
            await this.setConfig(selector, id);
            return;
        }
        if (!id || !this.sessionId || !this.modes || this.modes.currentModeId === id) return;
        if (!this.modes.availableModes.some(candidate => candidate.id === id))
            throw new Error("ACP mode " + id + " is unavailable.");
        const request: SetSessionModeRequest = { sessionId: this.sessionId, modeId: id };
        await this.connection?.request(methods.agent.session.setMode, request);
        this.modes.currentModeId = id;
    }

    async close(): Promise<void> {
        try {
            if (this.canCloseSession && this.connection && this.sessionId) {
                const request: CloseSessionRequest = { sessionId: this.sessionId };
                await withTimeout(this.connection.request(methods.agent.session.close, request), 750, "ACP session did not close.");
            }
        } catch { /* The process is stopped even if the agent cannot close the session. */ }
        finally {
            await this.process?.stop();
            // What the agent told as it closed has been taken. What still works ends with the session.
            this.endChildren();
            // Nothing of the children outlasts the session.
            this.children.clear();
            this.references.clear();
            this.tools.clear();
        }
    }

    private async permission(params: RequestPermissionRequest): Promise<RequestPermissionResponse> {
        const turn = this.active;
        const root = params.sessionId === this.sessionId;
        const child = root ? undefined : this.children.get(params.sessionId);
        // A child that was announced asks as the root session does.
        if (!turn || (!root && child?.announcedBy === undefined) || turn.signal.aborted)
            return { outcome: { outcome: "cancelled" } };

        // A child's calls have IDs of their own, so that a parent's call of the same ID lends this one nothing.
        const { toolCallId } = params.toolCall;
        const known = child ? child.tools.get(childToolId(child, toolCallId)) : this.tools.get(toolCallId);
        const tool = { ...known, ...params.toolCall };
        const name = tool.name ?? tool.title ?? "ACP tool";
        const readsSentFiles = tool.kind === "read" && !!tool.locations?.length && tool.locations.every(({ path }) => turn.hasFile(path));
        const decision = readsSentFiles ? "allowOnce" : await turn.permission({
            toolName: name,
            mcpServerName: findMcpServerName(this.host.options.mcpServers, tool.name),
            isReadOnly: tool.kind === "read" || tool.kind === "search" || tool.kind === "think",
            description: tool.title ?? undefined,
            options: params.options.map(option => ({ decision: decisions[option.kind], label: option.name })),
        });
        if (turn.signal.aborted)
            return { outcome: { outcome: "cancelled" } };

        const option = params.options.find(candidate => decisions[candidate.kind] === decision)
            ?? params.options.find(candidate => decision === "allowAlways" ? candidate.kind === "allow_once" : candidate.kind === "reject_once");
        return { outcome: option ? { outcome: "selected", optionId: option.optionId } : { outcome: "cancelled" } };
    }

    private buildMcpServers(): McpServer[] {
        return this.host.options.mcpServers.map(server => {
            const env = Object.entries(server.env ?? {}).map(([name, value]) => ({ name, value }));
            return { name: server.name, command: server.command, args: server.args ?? [], env };
        });
    }

    private update({ sessionId, update }: SessionNotification): void {
        if (update.sessionUpdate === "available_commands_update") {
            const suggestions: ComposerSuggestion[] = update.availableCommands.map(command => ({
                name: command.name, description: command.description, argumentHint: command.input?.hint, kind: "command", source: "acp",
            }));
            if (sessionId === this.sessionId) this.setSuggestions(suggestions);
            else if (this.sessionId === undefined) this.earlySuggestions = { sessionId, suggestions };
            return;
        }
        if (sessionId !== this.sessionId) {
            if (this.sessionOver || (!this.children.has(sessionId) && !this.references.has(sessionId))) return;
            switch (update.sessionUpdate) {
                case "agent_message_chunk":
                case "agent_thought_chunk":
                case "tool_call":
                case "tool_call_update":
                case "subagent_update": {
                    // Its row comes first, as it holds the rest. Until a turn holds it, only labels and states are kept.
                    const child = this.child(sessionId);
                    this.showChild(child);
                    if (update.sessionUpdate === "subagent_update") this.updateChild(update, sessionId);
                    else if (child.turnId !== undefined) this.stream(child.turnId, update, child);
                }
            }
            return;
        }
        if (update.sessionUpdate === "config_option_update") {
            this.configOptions = update.configOptions;
            return;
        }
        if (update.sessionUpdate === "session_info_update") {
            if (update.title) this.host.publishTitle(update.title);
            return;
        }
        if (update.sessionUpdate === "current_mode_update" && this.modes)
            this.modes.currentModeId = update.currentModeId;
        // A child's labels and state change between turns too.
        if (update.sessionUpdate === "subagent_update") {
            if (!this.sessionOver) this.updateChild(update, sessionId);
            return;
        }
        const turn = this.active;
        if (!turn) return;
        switch (update.sessionUpdate) {
            case "usage_update":
                turn.reportContextUsage({ usedTokens: update.used, contextWindowTokens: update.size });
                break;
            case "plan_update": {
                const plan = update.plan;
                if (plan.type === "items") {
                    turn.emit({ type: "planUpdated", planId: plan.planId,
                        steps: plan.entries.map(entry => ({ text: entry.content, status: planStatus(entry.status) })) });
                } else if (plan.type === "markdown") {
                    turn.emit({ type: "planUpdated", planId: plan.planId, steps: [], markdown: plan.content });
                }
                break;
            }
            case "plan_removed":
                turn.emit({ type: "planRemoved", planId: update.planId });
                break;
            case "plan":
                turn.emit({ type: "planUpdated", steps: update.entries.map(entry => ({ text: entry.content, status: planStatus(entry.status) })) });
                break;
            case "notice":
                if (update.severity === "error" || update.severity === "warning")
                    turn.emit({ type: "errorNotice", message: [update.title, update.description].filter(Boolean).join("\n") });
                break;
            default:
                this.stream(turn.request.turnId, update);
        }
    }

    // Tells what a session says and calls in a turn, which for a child may be one that has ended.
    private stream(turnId: string, update: SessionNotification["update"], child?: ChildSession): void {
        const buffer = child ?? this.root;
        const parentToolCallId = child?.rowId;
        switch (update.sessionUpdate) {
            case "agent_message_chunk":
                if (update.content.type !== "text") break;
                if (buffer.messageId !== (update.messageId ?? undefined)) this.completeMessage(turnId, buffer, parentToolCallId);
                buffer.messageId = update.messageId ?? undefined;
                buffer.message += update.content.text;
                this.emitTo(turnId, { type: "assistantTextDelta", text: update.content.text, messageId: buffer.messageId, parentToolCallId });
                break;
            case "agent_thought_chunk":
                if (update.content.type === "text")
                    this.emitTo(turnId, { type: "reasoningDelta", text: update.content.text, parentToolCallId });
                break;
            case "tool_call":
            case "tool_call_update": {
                const start = update.sessionUpdate === "tool_call";
                // Only a new call ends a message. After one cut at a call's update, its completion would replace it with the rest.
                if (start) this.completeMessage(turnId, buffer, parentToolCallId);
                const tools = child?.tools ?? this.tools;
                const toolCallId = child ? childToolId(child, update.toolCallId) : update.toolCallId;
                const previous = tools.get(toolCallId);
                const patch = Object.fromEntries(Object.entries(update).filter(([, value]) => value !== undefined));
                const tool: ToolCallUpdate = start ? { ...update, toolCallId }
                    : { ...previous, ...patch, toolCallId, _meta: { ...previous?._meta, ...update._meta } };
                tools.set(toolCallId, tool);
                const parent = parentToolCallId ?? parentOf(tool);
                const delegates = sessionReferences(tool).length > 0;
                if (start || (delegates && (!previous || !sessionReferences(previous).length || previous.title !== tool.title))
                    || (isBackground(tool) && (!previous || !isBackground(previous))))
                    this.startTool(turnId, tool, parent, delegates, child !== undefined);
                for (const id of sessionReferences(update)) this.refer(id, child?.id ?? this.sessionId!, turnId, toolCallId);
                this.updateTool(turnId, tool, tool.status, parent, child !== undefined);
                break;
            }
        }
    }

    private child(id: string): ChildSession {
        let child = this.children.get(id);
        if (!child) this.children.set(id, child = { id, rowId: childRowId(id), message: "", ended: false, tools: new Map() });
        return child;
    }

    // Merges what the session `sender` tells of a child. The first update of a child announces it.
    private updateChild(update: SubagentUpdate, sender: string): void {
        const child = this.child(update.sessionId);
        child.announcedBy ??= sender;
        const previous = child.state;
        if (update.state !== undefined) child.state = update.state ?? undefined;
        if (update.state?.state === "running" || update.state?.state === "requires_action") {
            if (child.ended) this.restart(child);
            child.ended = false;
        }
        if (update.title !== undefined) child.title = update.title?.trim() ? update.title : "";
        if (child.title === undefined) {
            const fallback = update._meta?.title ?? update._meta?.backgroundTitle;
            if (typeof fallback === "string" && fallback.trim()) child.title = fallback;
        }
        if (update.description !== undefined) child.description = update.description?.trim() ? update.description : "";
        // Metadata can name the call that started it too, by the ID that the call has in the announcing session.
        const named = sender === child.announcedBy ? parentOf(update) : undefined;
        const enclosing = this.enclosing(child);
        this.showChild(child, named !== undefined && enclosing ? childToolId(enclosing, named) : named);

        if (update.state === undefined) return;
        if (!child.state && previous?.state !== "running") return;
        if (child.state?.state !== "idle") {
            this.emitRow(child.turnId, { type: "toolCallUpdated", toolCallId: child.rowId,
                parentToolCallId: child.shown?.parentToolCallId,
                status: child.state?.state === "running" ? "running" : "pending" });
            return;
        }
        child.ended = true;
        // The calls that referred to it gave it the work that has ended, not what it is given next.
        this.references.delete(child.id);
        this.completeMessage(child.turnId, child, child.rowId);
        this.finishChild(child);
    }

    // Notes that a call of the session `sender` refers to a child, which the call may have started.
    private refer(id: string, sender: string, turnId: string, toolCallId: string): void {
        let calls = this.references.get(id);
        if (!calls) this.references.set(id, calls = new Map());
        if (!calls.has(sender)) calls.set(sender, { turnId, toolCallId });
        // A reference gives no row to a child that has none.
        const child = this.children.get(id);
        if (child?.shown) this.showChild(child);
    }

    // Tells the timeline of a child's row when it is new or has changed. Until a turn holds it, there is none.
    private showChild(child: ChildSession, named?: string): void {
        child.turnId ??= this.turnFor(child);
        if (child.turnId === undefined) return;
        // Once the row is under a call, no other reference moves it.
        child.startedBy ??= this.referrer(child) ?? named;
        const parentToolCallId = child.startedBy ?? this.enclosing(child)?.rowId;
        const { title, description, shown } = child;
        if (shown && shown.parentToolCallId === parentToolCallId && shown.title === title && shown.description === description)
            return;
        child.shown = { parentToolCallId, title, description };
        this.emitRow(child.turnId, { type: "toolCallStarted", toolCallId: child.rowId, parentToolCallId, toolName: "Subagent",
            isBackground: true, backgroundTitle: title, subagent: { description: title, role: description } });
        // A new row for a child that has no work left says so.
        if (!shown && child.ended) this.finishChild(child);
    }

    // The first call of the announcing session to refer to the child, if it is one of the turn that holds the row.
    private referrer(child: ChildSession): string | undefined {
        const calls = this.references.get(child.id);
        const call = child.announcedBy === undefined ? calls?.values().next().value : calls?.get(child.announcedBy);
        return call && call.turnId === child.turnId ? call.toolCallId : undefined;
    }

    // The child whose session announced this one.
    private enclosing(child: ChildSession): ChildSession | undefined {
        return child.announcedBy === undefined || child.announcedBy === this.sessionId ? undefined
            : this.children.get(child.announcedBy);
    }

    // The turn that a new row of a child goes to: that of the child that announced it, or else the running or last one.
    private turnFor(child: ChildSession): string | undefined {
        return this.enclosing(child)?.turnId ?? this.lastTurnId;
    }

    // What a child is given after its work has ended gets a row in the turn where it now runs.
    private restart(child: ChildSession): void {
        const turnId = this.turnFor(child);
        if (turnId === child.turnId) return;
        this.completeMessage(child.turnId, child, child.rowId);
        child.turnId = turnId;
        child.startedBy = undefined;
        child.shown = undefined;
        child.tools.clear();
    }

    // Ends a child's row as its work ended: completed, unless the work was cancelled or failed.
    private finishChild(child: ChildSession): void {
        const state = child.state?.state === "idle" ? child.state : undefined;
        const reason = state?.stopReason;
        const status = reason === "cancelled" ? "cancelled" : reason === "error" || reason === "refusal" ? "failed" : "completed";
        const message = reason === "error" && state && "error" in state ? record(state.error)?.message : undefined;
        this.emitRow(child.turnId, { type: "toolCallCompleted", toolCallId: child.rowId,
            parentToolCallId: child.shown?.parentToolCallId, status,
            outputs: typeof message === "string" && message ? [{ type: "text", text: message }] : undefined });
    }

    private startTool(turnId: string, tool: ToolCallUpdate, parentToolCallId: string | undefined, delegates: boolean,
        ofChild: boolean): void {
        const { toolCallId, name, title, rawInput } = tool;
        const background = isBackground(tool);
        const command = record(rawInput)?.command;
        this.emitRow(turnId, { type: "toolCallStarted", toolCallId, toolName: name ?? title ?? "ACP tool", input: rawInput,
            mcpServerName: findMcpServerName(this.host.options.mcpServers, name), parentToolCallId, isBackground: background,
            backgroundTitle: delegates ? title ?? name ?? undefined : background ? (typeof command === "string" ? command : title ?? undefined) : undefined },
            ofChild);
    }

    private updateTool(turnId: string, tool: ToolCallUpdate, status: ToolCallStatus | "cancelled" | null | undefined,
        parentToolCallId: string | undefined, ofChild: boolean): void {
        const { toolCallId, title, content, rawOutput } = tool;
        if (status === "completed" || status === "failed" || status === "cancelled")
            this.emitRow(turnId, { type: "toolCallCompleted", toolCallId, status, outputs: contentOutputs(content ?? rawOutput), parentToolCallId }, ofChild);
        else
            this.emitRow(turnId, { type: "toolCallUpdated", toolCallId, status: status === "pending" ? status : "running", message: title ?? undefined, parentToolCallId }, ofChild);
    }

    // Tells of a row. One of a child or of its call is kept while it is in progress, for the session's end to cancel it.
    private emitRow(turnId: string | undefined, event: RowEvent, ofChild = true): void {
        if (ofChild && turnId !== undefined) {
            const { toolCallId, parentToolCallId } = event;
            const key = JSON.stringify([turnId, toolCallId]);
            // A start leaves a row that has ended as it was. Only an update takes it up again.
            if (event.type === "toolCallCompleted") this.childRows.set(key, null);
            else if (event.type === "toolCallUpdated" || this.childRows.get(key) !== null)
                this.childRows.set(key, { turnId, toolCallId, parentToolCallId });
        }
        this.emitTo(turnId, event);
    }

    private forgetRows(turnId: string): void {
        for (const [key, row] of this.childRows) {
            if (row?.turnId === turnId) this.childRows.set(key, null);
        }
    }

    // Ends what the agent no longer can, as it is gone or its session closing: what a child was writing is complete, and
    // the rows still in progress are cancelled.
    private endChildren(): void {
        this.sessionOver = true;
        for (const child of this.children.values()) this.completeMessage(child.turnId, child, child.rowId);
        for (const row of this.childRows.values()) {
            if (!row) continue;
            const { turnId, ...ids } = row;
            this.emitRow(turnId, { type: "toolCallCompleted", ...ids, status: "cancelled" });
        }
    }

    private completeMessage(turnId: string | undefined, buffer: MessageBuffer, parentToolCallId?: string): void {
        if (buffer.message)
            this.emitTo(turnId, { type: "assistantMessageCompleted", text: buffer.message, messageId: buffer.messageId, parentToolCallId });
        buffer.message = "";
        buffer.messageId = undefined;
    }

    // Tells what comes of a turn, which may have ended meanwhile, as when a child goes on after it.
    private emitTo(turnId: string | undefined, event: TimelineEvent): void {
        if (turnId === undefined) return;
        if (this.active?.request.turnId === turnId) this.active.emit(event);
        else this.host.publishLate(event, turnId);
    }
}

function parentOf(tool: Pick<ToolCallUpdate, "_meta">): string | undefined {
    const parent = tool._meta?.parentToolCallId ?? tool._meta?.parent_tool_call_id;
    return typeof parent === "string" ? parent : undefined;
}

function isBackground(tool: ToolCallUpdate): boolean {
    return tool._meta?.isBackground === true || tool._meta?.background === true;
}
