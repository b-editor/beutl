import {
    client, methods, ndJsonStream, PROTOCOL_VERSION,
    type CancelNotification, type ClientContext, type CloseSessionRequest, type DeleteSessionRequest, type InitializeRequest,
    type LoadSessionRequest, type NewSessionRequest, type PromptRequest, type SetSessionConfigOptionRequest, type SetSessionModeRequest,
    type McpServer, type PermissionOptionKind, type RequestPermissionRequest, type RequestPermissionResponse,
    type SessionConfigOption, type SessionConfigSelectOption, type SessionNotification, type SessionModeState,
    type SessionOptionsRequest, type SessionOptionsResponse, type ToolCallStatus, type ToolCallUpdate,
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

function configOption(options: readonly SessionConfigOption[] | null | undefined, category: string): ConfigSelect | undefined {
    return options?.find(option => option.type === "select" && option.category === category) as ConfigSelect | undefined;
}

export class AcpAdapter implements Adapter {
    private process?: ProviderProcess;
    private receivedAuthUpdate = false;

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
    private message = "";
    private messageId?: string;
    private readonly tools = new Map<string, ToolCallUpdate>();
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
        void child.closed.then(message => this.host.disconnected(message));
        const stream = ndJsonStream(Writable.toWeb(child.child.stdin), Readable.toWeb(child.child.stdout) as ReadableStream<Uint8Array>);
        const clientConnection = client({ name: CLIENT_INFO.name })
            .onRequest(methods.client.session.requestPermission, ({ params }) => this.permission(params))
            .onNotification(methods.client.session.update, ({ params }) => this.update(params))
            .onNotification(methods.client.auth.statusUpdate, ({ params }) => {
                this.receivedAuthUpdate = true;
                this.applyAuthStatus(params.state);
            })
            .connect(stream);
        this.connectionSignal = clientConnection.signal;
        const connection = this.connection = clientConnection.agent;
        const initialize: InitializeRequest = {
            protocolVersion: PROTOCOL_VERSION,
            clientInfo: CLIENT_INFO,
            clientCapabilities: { plan: {} },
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
        if (initialized.agentCapabilities?.auth?.status != null)
            await this.queryAuthStatus(connection, child);
        return connection;
    }

    // Asked once for each process, and never again for a session that it starts afterwards.
    private async queryAuthStatus(connection: ClientContext, child: ProviderProcess): Promise<void> {
        try {
            const response = await withTimeout(Promise.race([
                connection.request(methods.agent.auth.status, {}),
                child.closed.then(() => undefined),
            ]), 1000, "ACP auth status timed out.");
            // A notification is a newer snapshot. Only the state may leave the adapter.
            if (response && !this.receivedAuthUpdate) this.applyAuthStatus(response.state);
        } catch {
            // An optional status check must never prevent session setup.
        }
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

    private applyAuthStatus(state: unknown): void {
        this.host.publishAuthStatus(state === "authenticated" || state === "unauthenticated"
            ? state : state === "not_required" ? "notRequired" : "unknown");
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
        this.tools.clear();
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
            this.completeMessage();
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
        if (sessionId !== this.sessionId) return;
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
            case "agent_message_chunk":
                if (update.content.type !== "text") break;
                if (this.messageId !== (update.messageId ?? undefined)) this.completeMessage();
                this.messageId = update.messageId ?? undefined;
                this.message += update.content.text;
                turn.emit({ type: "assistantTextDelta", text: update.content.text, messageId: this.messageId });
                break;
            case "agent_thought_chunk":
                if (update.content.type === "text")
                    turn.emit({ type: "reasoningDelta", text: update.content.text });
                break;
            case "tool_call": {
                this.completeMessage();
                this.tools.set(update.toolCallId, update);
                this.startTool(turn, update);
                this.updateTool(turn, update, update.status);
                break;
            }
            case "tool_call_update": {
                const previous = this.tools.get(update.toolCallId);
                const tool = { ...previous, ...update, _meta: { ...previous?._meta, ...update._meta } };
                this.tools.set(update.toolCallId, tool);
                if (isBackground(tool) && (!previous || !isBackground(previous))) this.startTool(turn, tool);
                this.updateTool(turn, tool, tool.status);
                break;
            }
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
        }
    }

    private startTool(turn: Turn, tool: ToolCallUpdate): void {
        const { toolCallId, name, title, rawInput } = tool;
        const background = isBackground(tool);
        const command = record(rawInput)?.command;
        turn.emit({ type: "toolCallStarted", toolCallId, toolName: name ?? title ?? "ACP tool", input: rawInput,
            mcpServerName: findMcpServerName(this.host.options.mcpServers, name), parentToolCallId: parentOf(tool), isBackground: background,
            backgroundTitle: background ? (typeof command === "string" ? command : title ?? undefined) : undefined });
    }

    private updateTool(turn: Turn, tool: ToolCallUpdate, status: ToolCallStatus | "cancelled" | null | undefined): void {
        const { toolCallId, title, content, rawOutput } = tool;
        const parentToolCallId = parentOf(tool);
        if (status === "completed" || status === "failed" || status === "cancelled")
            turn.emit({ type: "toolCallCompleted", toolCallId, status, outputs: contentOutputs(content ?? rawOutput), parentToolCallId });
        else
            turn.emit({ type: "toolCallUpdated", toolCallId, status: status === "pending" ? status : "running", message: title ?? undefined, parentToolCallId });
    }

    private completeMessage(): void {
        if (this.message)
            this.active?.emit({ type: "assistantMessageCompleted", text: this.message, messageId: this.messageId });
        this.message = "";
        this.messageId = undefined;
    }
}

function parentOf(tool: ToolCallUpdate): string | undefined {
    const parent = tool._meta?.parentToolCallId ?? tool._meta?.parent_tool_call_id;
    return typeof parent === "string" ? parent : undefined;
}

function isBackground(tool: ToolCallUpdate): boolean {
    return tool._meta?.isBackground === true || tool._meta?.background === true;
}
