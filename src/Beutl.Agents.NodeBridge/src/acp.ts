import {
    client, methods, ndJsonStream, PROTOCOL_VERSION,
    type CancelNotification, type ClientContext, type CloseSessionRequest, type DeleteSessionRequest, type InitializeRequest,
    type LoadSessionRequest, type NewSessionRequest, type PromptRequest, type SetSessionConfigOptionRequest, type SetSessionModeRequest,
    type McpServer, type PermissionOptionKind, type RequestPermissionRequest, type RequestPermissionResponse,
    type SessionConfigOption, type SessionConfigSelectOption, type SessionNotification, type SessionModeState,
    type StateUpdate, type SubagentUpdate, type ToolCallStatus, type ToolCallUpdate,
} from "@agentclientprotocol/sdk";
import { Readable, Writable } from "node:stream";
import { ProviderProcess } from "./process.js";
import { type Adapter, type AdapterHost, type ComposerSuggestion, type Decision, type ModelDescriptor, type PermissionMode, type Turn, type TurnResult, CLIENT_INFO, contentOutputs, findMcpServerName, planStatus, record, runForAnswer, withTimeout } from "./protocol.js";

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

function values(option?: ConfigSelect): SessionConfigSelectOption[] {
    return option?.options.flatMap(item => "options" in item ? item.options : [item]) ?? [];
}

interface MessageBuffer {
    message: string;
    messageId?: string;
}

interface ChildSession extends MessageBuffer {
    rowId: string;
    started: boolean;
    parentToolCallId?: string;
    // Preserve explicit clears as empty strings on the timeline. Only undefined allows metadata fallback.
    title?: string;
    description?: string;
    state?: StateUpdate;
}

function childRowId(id: string): string {
    return "subagent:" + id;
}

function sessionReferences(tool: ToolCallUpdate): string[] {
    return tool.content?.flatMap(item => item.type === "session" && typeof item.sessionId === "string" && item.sessionId.length
        ? [item.sessionId] : []) ?? [];
}

export class AcpAdapter implements Adapter {
    private process?: ProviderProcess;
    private connection?: ClientContext;
    private sessionId?: string;
    private modes?: SessionModeState | null;
    private configOptions: SessionConfigOption[] = [];
    private legacyModels?: LegacyModels | null;
    private initialModel?: string;
    private configuredModel?: string;
    private configuredEffort?: string;
    private readonly effortDefaults = new Map<string | undefined, string>();
    private canCloseSession = false;
    private canDeleteSession = false;
    private active?: Turn;
    private readonly root: MessageBuffer = { message: "" };
    private readonly children = new Map<string, ChildSession>();
    private readonly childParents = new Map<string, string>();
    private readonly tools = new Map<string, ToolCallUpdate>();
    private suggestions?: ComposerSuggestion[];
    private earlySuggestions?: { sessionId: string; suggestions: ComposerSuggestion[] };
    private readonly commandsReceived = Promise.withResolvers<void>();

    constructor(private readonly host: AdapterHost) {}

    async open(): Promise<void> {
        const options = this.host.options;
        const child = this.process = new ProviderProcess(this.host, options.executablePath, options.arguments ?? []);
        void child.closed.then(message => this.host.disconnected(message));
        const stream = ndJsonStream(Writable.toWeb(child.child.stdin), Readable.toWeb(child.child.stdout) as ReadableStream<Uint8Array>);
        const connection = this.connection = client({ name: CLIENT_INFO.name })
            .onRequest(methods.client.session.requestPermission, ({ params }) => this.permission(params))
            .onNotification(methods.client.session.update, ({ params }) => this.update(params))
            .connect(stream).agent;
        const initialize: InitializeRequest = {
            protocolVersion: PROTOCOL_VERSION,
            clientInfo: CLIENT_INFO,
            clientCapabilities: { subagents: {} },
        };
        const initialized = await Promise.race([
            connection.request(methods.agent.initialize, initialize),
            child.closed.then(message => { throw new Error(message); }),
        ]);
        if (initialized.protocolVersion !== PROTOCOL_VERSION)
            throw new Error("Unsupported ACP protocol version " + initialized.protocolVersion + ".");
        this.canCloseSession = !!initialized.agentCapabilities?.sessionCapabilities?.close;
        this.canDeleteSession = !!initialized.agentCapabilities?.sessionCapabilities?.delete;

        const mcpServers = this.buildMcpServers();
        const request: NewSessionRequest = { cwd: options.workingDirectory, mcpServers };
        const canLoadSession = Boolean(initialized.agentCapabilities?.loadSession);
        let session;
        if (options.externalSessionId && canLoadSession) {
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
        this.modes = session.modes;
        this.configOptions = session.configOptions ?? [];
        this.legacyModels = (session as { models?: LegacyModels }).models;
        this.initialModel = this.config("model")?.currentValue ?? this.legacyModels?.currentModelId;
        this.rememberEffortDefault(this.initialModel);
        this.host.saveSessionId(canLoadSession ? this.sessionId : undefined);
        await this.setMode(options.permissionMode);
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
        return this.configOptions.find(option => option.type === "select" && option.category === category) as ConfigSelect | undefined;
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
        this.tools.clear();
        this.children.clear();
        this.childParents.clear();
        try {
            const request: PromptRequest = {
                sessionId: this.sessionId,
                prompt: [{ type: "text", text: turn.prompt }],
            };
            const result = await this.connection.request(methods.agent.session.prompt, request);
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
            this.completeMessage(turn, this.root);
            for (const child of this.children.values()) this.completeMessage(turn, child, child.rowId);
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
        }
    }

    private async permission(params: RequestPermissionRequest): Promise<RequestPermissionResponse> {
        const turn = this.active;
        if (!turn || params.sessionId !== this.sessionId || turn.signal.aborted)
            return { outcome: { outcome: "cancelled" } };

        const tool = { ...this.tools.get(params.toolCall.toolCallId), ...params.toolCall };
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
            if (!this.active || (!this.children.has(sessionId) && !this.childParents.has(sessionId))) return;
            switch (update.sessionUpdate) {
                case "agent_message_chunk":
                case "agent_thought_chunk":
                case "tool_call":
                case "tool_call_update":
                case "subagent_update":
                    const child = this.children.get(sessionId) ?? this.updateChild(this.active, { sessionId });
                    this.stream(this.active, update, child);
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
        const turn = this.active;
        if (!turn) return;
        switch (update.sessionUpdate) {
            case "usage_update":
                turn.reportContextUsage({ usedTokens: update.used, contextWindowTokens: update.size });
                break;
            case "plan":
                turn.emit({ type: "planUpdated", steps: update.entries.map(entry => ({ text: entry.content, status: planStatus(entry.status) })) });
                break;
            case "notice":
                if (update.severity === "error" || update.severity === "warning")
                    turn.emit({ type: "errorNotice", message: [update.title, update.description].filter(Boolean).join("\n") });
                break;
            default:
                this.stream(turn, update);
        }
    }

    private stream(turn: Turn, update: SessionNotification["update"], child?: ChildSession): void {
        const buffer = child ?? this.root;
        const parentToolCallId = child?.rowId;
        switch (update.sessionUpdate) {
            case "subagent_update":
                this.updateChild(turn, update, parentToolCallId);
                break;
            case "agent_message_chunk":
                if (update.content.type !== "text") break;
                if (buffer.messageId !== (update.messageId ?? undefined)) this.completeMessage(turn, buffer, parentToolCallId);
                buffer.messageId = update.messageId ?? undefined;
                buffer.message += update.content.text;
                turn.emit({ type: "assistantTextDelta", text: update.content.text, messageId: buffer.messageId, parentToolCallId });
                break;
            case "agent_thought_chunk":
                if (update.content.type === "text")
                    turn.emit({ type: "reasoningDelta", text: update.content.text, parentToolCallId });
                break;
            case "tool_call":
            case "tool_call_update": {
                const start = update.sessionUpdate === "tool_call";
                if (start || child) this.completeMessage(turn, buffer, parentToolCallId);
                const toolCallId = child ? "child-tool:" + JSON.stringify([child.rowId, update.toolCallId]) : update.toolCallId;
                const previous = this.tools.get(toolCallId);
                const patch = Object.fromEntries(Object.entries(update).filter(([, value]) => value !== undefined));
                const tool: ToolCallUpdate = start ? { ...update, toolCallId }
                    : { ...previous, ...patch, toolCallId, _meta: { ...previous?._meta, ...update._meta } };
                this.tools.set(toolCallId, tool);
                const references = sessionReferences(update);
                const parent = parentToolCallId ?? parentOf(tool);
                const delegates = sessionReferences(tool).length > 0;
                if (start || (delegates && (!previous || !sessionReferences(previous).length || previous.title !== tool.title))
                    || (isBackground(tool) && (!previous || !isBackground(previous))))
                    this.startTool(turn, tool, parent, delegates);
                for (const sessionId of references) {
                    this.childParents.set(sessionId, toolCallId);
                    if (this.children.has(sessionId)) this.updateChild(turn, { sessionId });
                }
                this.updateTool(turn, tool, tool.status, parent);
                break;
            }
        }
    }

    private updateChild(turn: Turn, update: SubagentUpdate, enclosingRow?: string): ChildSession {
        const id = update.sessionId;
        let child = this.children.get(id);
        if (!child) {
            child = { rowId: childRowId(id), started: false, message: "" };
            this.children.set(id, child);
        }
        const { rowId: toolCallId, title, description, state } = child;
        const parentToolCallId = this.childParents.get(id) ?? parentOf(update) ?? child.parentToolCallId ?? enclosingRow;
        if (update.title !== undefined) child.title = update.title?.trim() ? update.title : "";
        if (child.title === undefined) {
            const fallback = update._meta?.title ?? update._meta?.backgroundTitle;
            if (typeof fallback === "string" && fallback.trim()) child.title = fallback;
        }
        if (update.description !== undefined) child.description = update.description?.trim() ? update.description : "";
        if (!child.started || child.parentToolCallId !== parentToolCallId || title !== child.title || description !== child.description) {
            child.started = true;
            child.parentToolCallId = parentToolCallId;
            turn.emit({ type: "toolCallStarted", toolCallId, parentToolCallId, toolName: "Subagent", isBackground: true,
                backgroundTitle: child.title, subagent: { description: child.title, role: child.description } });
        }

        if (update.state === undefined) return child;
        child.state = update.state ?? undefined;
        if (!child.state && state?.state !== "running") return child;
        if (child.state?.state !== "idle") {
            turn.emit({ type: "toolCallUpdated", toolCallId, parentToolCallId,
                status: child.state?.state === "running" ? "running" : "pending" });
            return child;
        }

        this.completeMessage(turn, child, toolCallId);
        const reason = child.state.stopReason;
        const status = reason === "cancelled" ? "cancelled" : reason === "error" || reason === "refusal" ? "failed" : "completed";
        const message = reason === "error" && "error" in child.state ? record(child.state.error)?.message : undefined;
        turn.emit({ type: "toolCallCompleted", toolCallId, parentToolCallId, status,
            outputs: typeof message === "string" && message ? [{ type: "text", text: message }] : undefined });
        return child;
    }

    private startTool(turn: Turn, tool: ToolCallUpdate, parentToolCallId: string | undefined, delegates: boolean): void {
        const { toolCallId, name, title, rawInput } = tool;
        const background = isBackground(tool);
        const command = record(rawInput)?.command;
        turn.emit({ type: "toolCallStarted", toolCallId, toolName: name ?? title ?? "ACP tool", input: rawInput,
            mcpServerName: findMcpServerName(this.host.options.mcpServers, name), parentToolCallId, isBackground: background,
            backgroundTitle: delegates ? title ?? name ?? undefined : background ? (typeof command === "string" ? command : title ?? undefined) : undefined });
    }

    private updateTool(turn: Turn, tool: ToolCallUpdate, status: ToolCallStatus | "cancelled" | null | undefined,
        parentToolCallId?: string): void {
        const { toolCallId, title, content, rawOutput } = tool;
        if (status === "completed" || status === "failed" || status === "cancelled")
            turn.emit({ type: "toolCallCompleted", toolCallId, status, outputs: contentOutputs(content ?? rawOutput), parentToolCallId });
        else
            turn.emit({ type: "toolCallUpdated", toolCallId, status: status === "pending" ? status : "running", message: title ?? undefined, parentToolCallId });
    }

    private completeMessage(turn: Turn, buffer: MessageBuffer, parentToolCallId?: string): void {
        if (buffer.message)
            turn.emit({ type: "assistantMessageCompleted", text: buffer.message, messageId: buffer.messageId, parentToolCallId });
        buffer.message = "";
        buffer.messageId = undefined;
    }
}

function parentOf(tool: Pick<ToolCallUpdate, "_meta">): string | undefined {
    const parent = tool._meta?.parentToolCallId ?? tool._meta?.parent_tool_call_id;
    return typeof parent === "string" ? parent : undefined;
}

function isBackground(tool: ToolCallUpdate): boolean {
    return tool._meta?.isBackground === true || tool._meta?.background === true;
}
