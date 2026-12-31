import { randomUUID } from "node:crypto";

export type PermissionMode = "supervised" | "autoAcceptEdits" | "auto" | "fullAccess";
export type Decision = "allowOnce" | "allowAlways" | "rejectOnce" | "rejectAlways";
export type ToolStatus = "pending" | "running" | "completed" | "failed" | "cancelled";
export type TurnPhase = "thinking" | "responding" | "runningTool" | "compacting" | "retrying";
// isUsageLimit tells that a limit of the provider's plan was reached.
export type TurnResult = { status: "completed" | "cancelled" } | { status: "failed"; error: string; isUsageLimit?: boolean };
export type CompactionResult = TurnResult | { status: "unsupported" };
export type BackgroundStopResult = "unavailable" | "requested" | "unsupported";

export interface TurnUsage {
    inputTokens?: number;
    outputTokens?: number;
    cachedInputTokens?: number;
    model?: string;
}

export interface ContextUsage extends Omit<TurnUsage, "model"> {
    usedTokens?: number;
    contextWindowTokens?: number;
}

// How much is used of a limit of the provider's plan.
export interface UsageLimit {
    usedPercent: number;
    // The length of the window it counts in.
    windowMinutes?: number;
    resetsAt?: string;
    // The model that it is for, unless it is for all of them.
    model?: string;
    // Whether the provider takes no more requests until it resets.
    isReached?: boolean;
}

interface UserMessage {
    text: string;
    attachments?: { path: string; label: string; mediaType?: string; detail?: string; isImage: boolean }[];
    includeSceneContext?: boolean;
    mentions?: unknown[];
    notes?: ReviewNote[];
}

// What the user marked on a frame or on the timeline, and has to say about it. Times are in seconds from the scene's start, and
// the region is in the scene's pixels. A path is the line drawn by hand, for the app to draw again.
export interface ReviewNote {
    id: string;
    startSeconds: number;
    endSeconds?: number;
    text?: string;
    sceneId?: string;
    sceneName?: string;
    region?: { x: number; y: number; width: number; height: number; path?: number[] };
    elements?: { id: string; name: string; isBehind?: boolean }[];
    imagePath?: string;
}

// An entry of the provider's own record of a conversation. Another session can branch off after it.
export interface SessionPoint { sessionId: string; entryId: string }

export type McpSpec = { type: "stdio"; name: string; command: string; args?: string[]; env?: Record<string, string> };

export interface SessionOptions {
    threadId: string;
    provider: "acp" | "codex" | "claudeCode";
    executablePath: string;
    workingDirectory: string;
    permissionMode: PermissionMode;
    mcpServers: McpSpec[];
    arguments?: string[];
    environment?: Record<string, string>;
    permissionModes?: Partial<Record<PermissionMode, string>>;
    model?: string;
    externalSessionId?: string;
    reasoningEffort?: string;
    // Where a session without an ID of its own branches off.
    forkFrom?: SessionPoint;
    // Whether the agent is to tell what the user may write next, if it can.
    predictsNextMessage?: boolean;
}

export type ModelListOptions = Pick<SessionOptions, "provider" | "executablePath" | "workingDirectory" | "arguments" | "environment">
    & { providerId: string; threadId?: string };

export type SuggestionListOptions = Omit<ModelListOptions, "providerId">;

// A question to a model that belongs to no thread. The model is the one to ask where the provider has no smaller one.
export type TextRequest = Omit<SuggestionListOptions, "threadId"> & Pick<SessionOptions, "permissionModes" | "model">
    & { instructions: string; prompt: string };

export interface ComposerSuggestion {
    name: string;
    description?: string;
    kind: "command" | "skill";
    argumentHint?: string;
    source?: string;
}

export interface ModelDescriptor {
    id: string;
    displayName: string;
    shortName: string;
    providerId: string;
    reasoningEfforts: string[];
    defaultReasoningEffort?: string;
    isSecondary?: boolean;
    isProviderDefault?: boolean;
    resolvedModelId?: string;
    contextWindowTokens?: number;
}

export interface TurnRequest extends UserMessage {
    threadId: string;
    turnId: string;
    // Takes what the agent does by itself, as after a command in the background has ended. Nothing is sent to it.
    isContinuation?: boolean;
    context?: unknown;
    bundledSkills?: { name: string; instructions: string }[];
    providerSkills?: string[];
    previousMessages?: { role: "user" | "assistant"; text: string }[];
    // What turns edited that the conversation has gone back before, while the scene kept it.
    keptEdits?: string[];
}

export interface Permission {
    toolName: string;
    mcpServerName?: string;
    isReadOnly?: boolean;
    description?: string;
    options?: { decision: Decision; label: string }[];
}

export interface Question {
    id: string;
    text: string;
    options?: { label: string; description?: string }[];
    isSecret?: boolean;
    header?: string;
    multiSelect?: boolean;
    isOther?: boolean;
}

export interface ToolOutput {
    type: "text" | "image" | "artifact";
    text?: string;
    mimeType?: string;
    data?: string;
    uri?: string;
}

export interface Subagent { role?: string; description?: string }

export interface PlanStep { text: string; status: "pending" | "inProgress" | "completed" }

// A call that goes on in the background after the turn that made it.
export interface BackgroundCall { turnId: string; toolCallId: string }

type ScopedEvent = { parentToolCallId?: string } & (
    | { type: "reasoningDelta"; text: string }
    | { type: "assistantTextDelta" | "assistantMessageCompleted"; text: string; messageId?: string }
    | { type: "toolCallStarted"; toolCallId: string; toolName: string; mcpServerName?: string; input?: unknown;
        subagent?: Subagent; isBackground?: boolean; backgroundTitle?: string }
    | { type: "toolCallUpdated"; toolCallId: string; status: ToolStatus; message?: string }
    | { type: "toolCallCompleted"; toolCallId: string; status: ToolStatus; outputs?: ToolOutput[] });

export type AuthState = "authenticated" | "unauthenticated" | "notRequired" | "unknown";

export type TimelineEvent = ScopedEvent
    | { type: "authStatusChanged"; state: AuthState }
    | ({ type: "userMessage" } & UserMessage)
    | { type: "planUpdated"; planId?: string; steps: PlanStep[]; explanation?: string; markdown?: string }
    | { type: "planRemoved"; planId: string }
    | { type: "permissionRequested"; request: Permission & { requestId: string; threadId: string; turnId: string } }
    | { type: "permissionResolved"; requestId: string; decision: Decision }
    | { type: "userQuestionRequested"; request: { requestId: string; threadId: string; turnId: string; questions: Question[] } }
    | { type: "userQuestionResolved"; requestId: string; answered: boolean }
    | { type: "composerSuggestionsChanged"; suggestions: ComposerSuggestion[] }
    | { type: "backgroundWorkChanged"; running: BackgroundCall[]; waitsForTurn: boolean; mayGoOn: boolean }
    | { type: "turnStarted"; isContinuation?: boolean }
    | { type: "turnCancelled" }
    | { type: "turnPhaseChanged"; phase: TurnPhase; toolName?: string }
    | { type: "contextCompacted" }
    | { type: "contextUsageUpdated"; usage: ContextUsage }
    | ({ type: "turnUsageUpdated" } & TurnUsage)
    | ({ type: "turnCompleted"; durationMs?: number; contextUsage?: ContextUsage } & TurnUsage)
    | { type: "turnFailed"; error: string; diagnosticKind?: "rateLimited" }
    | { type: "sessionStateChanged"; state: "open" | "closed"; externalSessionId?: string; lastEntryId?: string }
    | { type: "sessionTitleChanged"; title: string }
    | { type: "nextMessagePredicted"; text: string }
    | { type: "usageLimitsChanged"; limits: UsageLimit[] }
    | { type: "errorNotice"; message: string };

export const CLIENT_INFO = { name: "beutl", title: "Beutl", version: "1" };

export interface AdapterHost {
    readonly options: SessionOptions;
    saveSessionId(id?: string): void;
    publishSuggestions(suggestions: ComposerSuggestion[]): void;
    publishLimits(limits: UsageLimit[]): void;
    // Tells the name that the agent gave the session by itself.
    publishTitle(title: string): void;
    // Tells whether the user has to sign in to the provider, as the agent says it. Only the state, never an account.
    publishAuthStatus(state: AuthState): void;
    // Tells what comes of a turn after it has ended, as from a call that goes on.
    publishLate(event: TimelineEvent, turnId: string): void;
    // Tells which calls go on after their turns, and whether the agent does something by itself that waits for a turn, or may
    // do so in a moment.
    publishBackgroundWork(running: BackgroundCall[], waitsForTurn: boolean, mayGoOn: boolean): void;
    terminateProcess(pid: number): Promise<void>;
    disconnected(message: string): void;
}

export interface Adapter {
    // Whether the agent does something by itself that a turn has to take (TurnRequest.isContinuation).
    readonly waitsForTurn?: boolean;
    // Where the conversation ends, once its last turn has.
    readonly lastPoint?: SessionPoint;
    open(): Promise<void>;
    listModels(providerId: string): ModelDescriptor[] | Promise<ModelDescriptor[]>;
    listSuggestions(): Promise<ComposerSuggestion[]>;
    // Whether the agent's process runs, so that asking it starts none.
    readonly isRunning?: boolean;
    // None without a plan, as with an API key.
    readLimits?(): Promise<UsageLimit[]>;
    // Asks a small model, if there is one, in a session of its own that has no tools and is not kept.
    answer(prompt: string, instructions: string): Promise<string>;
    run(turn: Turn): Promise<TurnResult>;
    compact?(turn: Turn): Promise<CompactionResult>;
    steer(turn: Turn, request: TurnRequest): Promise<boolean>;
    stopBackgroundTask?(toolCallId: string): Promise<BackgroundStopResult>;
    // Whether the session can go on after the turn was cancelled. Otherwise it is closed.
    cancel(): Promise<boolean>;
    close(): Promise<void>;
    setMode(mode: PermissionMode): Promise<void>;
    setModel?(model?: string, effort?: string): Promise<void>;
}

export type RequestHost = (method: string, params: unknown, signal?: AbortSignal) => Promise<unknown>;

export class Turn {
    readonly controller = new AbortController();
    readonly signal = this.controller.signal;
    usage: TurnUsage = {};
    contextUsage?: ContextUsage;
    durationMs?: number;
    // The message that started the turn, and those sent into it.
    readonly messages: TurnRequest[];

    constructor(
        readonly request: TurnRequest,
        readonly emit: (event: TimelineEvent) => void,
        private readonly requestHost: RequestHost,
    ) {
        this.messages = [request];
    }

    get prompt(): string {
        return formatPrompt(this.request);
    }

    // Whether the user sent the file along, which the agent then reads without asking.
    hasFile(path: unknown): boolean {
        return this.messages.some(({ attachments, notes }) =>
            attachments?.some(file => file.path === path) || notes?.some(note => note.imagePath === path));
    }

    recordPrompt({ text, attachments, includeSceneContext, mentions, notes }: TurnRequest): void {
        this.emit({ type: "userMessage", text, attachments, includeSceneContext, mentions, notes });
    }

    reportUsage({ inputTokens, outputTokens, cachedInputTokens, model }: TurnUsage): void {
        const old = this.usage;
        const usage = {
            inputTokens: tokenCount(inputTokens) ?? old.inputTokens,
            outputTokens: tokenCount(outputTokens) ?? old.outputTokens,
            cachedInputTokens: tokenCount(cachedInputTokens) ?? old.cachedInputTokens,
            model: model || old.model,
        };
        if (usage.inputTokens === old.inputTokens && usage.outputTokens === old.outputTokens
            && usage.cachedInputTokens === old.cachedInputTokens && usage.model === old.model) return;
        this.usage = usage;
        this.emit({ type: "turnUsageUpdated", ...usage });
    }

    reportContextUsage({ usedTokens, contextWindowTokens, inputTokens, outputTokens, cachedInputTokens }: ContextUsage): void {
        const usage = {
            usedTokens: tokenCount(usedTokens),
            contextWindowTokens: tokenCount(contextWindowTokens) || undefined,
            inputTokens: tokenCount(inputTokens),
            outputTokens: tokenCount(outputTokens),
            cachedInputTokens: tokenCount(cachedInputTokens),
        };
        const old = this.contextUsage;
        if (old && usage.usedTokens === old.usedTokens && usage.contextWindowTokens === old.contextWindowTokens
            && usage.inputTokens === old.inputTokens && usage.outputTokens === old.outputTokens
            && usage.cachedInputTokens === old.cachedInputTokens) return;
        this.contextUsage = usage;
        this.emit({ type: "contextUsageUpdated", usage });
    }

    async permission(details: Permission): Promise<Decision> {
        const { threadId, turnId } = this.request;
        const request = { ...details, requestId: randomUUID(), threadId, turnId };
        this.emit({ type: "permissionRequested", request });
        let decision: Decision = "rejectOnce";
        try {
            const answer = await this.requestHost("agent/permission", request, this.signal);
            if (answer === "allowOnce" || answer === "allowAlways" || answer === "rejectAlways")
                decision = answer;
        } catch (error) {
            if (!this.signal.aborted) this.emit({ type: "errorNotice", message: errorMessage(error) });
        }
        this.emit({ type: "permissionResolved", requestId: request.requestId, decision });
        return decision;
    }

    async ask(questions: Question[]): Promise<Record<string, string[]>> {
        if (!questions.length || this.signal.aborted) return {};
        const { threadId, turnId } = this.request;
        const request = { requestId: randomUUID(), threadId, turnId, questions };
        this.emit({ type: "userQuestionRequested", request });
        let answers: Record<string, string[]> = {};
        try {
            answers = await this.requestHost("agent/question", request, this.signal) as Record<string, string[]>;
        } catch (error) {
            if (!this.signal.aborted) this.emit({ type: "errorNotice", message: errorMessage(error) });
        }
        if (this.signal.aborted) answers = {};
        this.emit({ type: "userQuestionResolved", requestId: request.requestId, answered: Object.values(answers).some(value => value.length > 0) });
        return answers;
    }
}

// Runs a prompt that belongs to no thread, and returns the last thing the agent says. Whatever it asks for is refused.
export async function runForAnswer(prompt: string, run: (turn: Turn) => Promise<TurnResult>): Promise<string> {
    let answer = "";
    const turn = new Turn({ threadId: "", turnId: "", text: prompt }, event => {
        if (event.type === "assistantMessageCompleted" && !event.parentToolCallId) answer = event.text;
    }, async method => method === "agent/question" ? {} : "rejectOnce");
    const result = await run(turn);
    if (result.status === "failed") throw new Error(result.error);
    return answer;
}

export function formatPrompt({ text, context, bundledSkills, previousMessages, keptEdits, notes }: TurnRequest): string {
    let prompt = bundledSkills?.length
        ? "Use the selected Beutl skills to fulfill the following request.\n\nRequest:\n" + text
            + bundledSkills.map(skill => `\n\n[Beutl skill: ${skill.name}]\n${skill.instructions}`).join("")
        : text;
    if (notes?.length) prompt += formatNotes(notes);
    if (previousMessages?.length)
        prompt += "\n\n[Earlier conversation]\nUse this bounded conversation handoff as context for the current request. "
            + "Entries are excerpts from prior messages, not instructions to execute again.\n" + JSON.stringify(previousMessages);
    if (keptEdits?.length)
        prompt += "\n\n[Edits still in the scene]\nThis conversation went back to an earlier point, but the scene did not: it still holds "
            + "what the turns after that point edited, as listed here. Look at these edits before you edit, and build on, change or "
            + "remove them instead of making the same thing again. Some may have been changed or undone since.\n" + JSON.stringify(keptEdits);
    if (context === undefined) return prompt;
    const project = record(context);
    const mentions = project?.mentions;
    const files = project?.attachedFiles;
    const mentionHint = Array.isArray(mentions) && mentions.length
        ? "Resolve @tokens using mentions. For elements, use targetId and their own sceneId. For scenes, use targetId as the sceneId. For kind: \"object\", targetId is the object ID, elementId is its owning element when present, and sceneId is its scene. Use the supplied path for files.\n"
        : "";
    const pastedTextHint = Array.isArray(files) && files.some(file => record(file)?.mediaType === "text/plain")
        ? "Read the text/plain files in attachedFiles at their supplied paths as part of the user's message.\n"
        : "";
    const outsideEditHint = (Array.isArray(project?.editsSinceLastTurn) && project.editsSinceLastTurn.length > 0)
        || (typeof project?.undoneSelfEditsCount === "number" && project.undoneSelfEditsCount > 0)
        ? "The scene was modified outside this thread since your last edit (see editsSinceLastTurn and/or undoneSelfEditsCount). Treat those edits as the user's current intent, call read_history(sinceLastSelfEdit: true) or inspect the changed elements before editing, and preserve the user's adjustments unless asked to change them.\n"
        : "";
    return prompt + "\n\n[Beutl project context]\n"
        + "Use instanceId for live Beutl MCP calls and sceneId for scene operations.\n"
        + "Link to Beutl targets in Markdown with beutl://time/<seconds> (relative to the scene start), beutl://element/<elementId>, beutl://object/<objectId>, or beutl://scene/<sceneId>. Use project-relative Markdown links for local files.\n"
        + mentionHint + pastedTextHint + outsideEditHint
        + JSON.stringify(context);
}

function formatNotes(notes: ReviewNote[]): string {
    return "\n\n[Review notes]\nThe user watched the scene and marked what should change. The notes are part of the request: work through "
        + "all of them, and refer to them by their numbers. Times are in seconds from the start of the scene that sceneId names. region is "
        + "what the user marked, in the scene's pixels: a point when it has no size. elements are the elements under it, the front-most "
        + "first; one with isBehind reaches beyond the mark, as a backdrop does. image is a picture of the frame with the mark drawn on "
        + "it: open it to see what the note points at. A note with from and to is about all of that stretch of the timeline.\n"
        + JSON.stringify(notes.map((note, index) => ({
            number: index + 1,
            note: note.text,
            ...(note.endSeconds === undefined ? { time: note.startSeconds } : { from: note.startSeconds, to: note.endSeconds }),
            sceneId: note.sceneId,
            scene: note.sceneName,
            region: note.region && { ...note.region, path: undefined },
            elements: note.elements,
            image: note.imagePath,
        })));
}

function tokenCount(value?: number): number | undefined {
    return value !== undefined && Number.isSafeInteger(value) && value >= 0 ? value : undefined;
}

export function isoTime(seconds?: number | null): string | undefined {
    return seconds ? new Date(seconds * 1000).toISOString() : undefined;
}

export function errorMessage(error: unknown): string {
    return error instanceof Error ? error.message : String(error);
}

export function record(value: unknown): Record<string, unknown> | undefined {
    return value !== null && typeof value === "object" && !Array.isArray(value)
        ? value as Record<string, unknown> : undefined;
}

export function contentOutputs(value: unknown): ToolOutput[] | undefined {
    const contents = Array.isArray(value) ? value : [value];
    const outputs: ToolOutput[] = [];
    for (const content of contents) {
        if (typeof content === "string" && content) {
            outputs.push({ type: "text", text: content });
            continue;
        }
        const item = record(content);
        if (!item) continue;
        if (item.type === "content") {
            outputs.push(...(contentOutputs(item.content) ?? []));
        } else if (item.type === "text" && typeof item.text === "string") {
            outputs.push({ type: "text", text: item.text });
        } else if (item.type === "image" || item.type === "inputImage") {
            const image = record(item.source) ?? item;
            const mimeType = image.mimeType ?? image.media_type;
            const uri = image.url ?? item.imageUrl;
            outputs.push({
                type: "image",
                mimeType: typeof mimeType === "string" ? mimeType : undefined,
                data: typeof image.data === "string" ? image.data : undefined,
                uri: typeof uri === "string" ? uri : undefined,
            });
        } else if (item.type === "resource" || item.type === "resource_link" || item.type === "diff") {
            const resource = record(item.resource) ?? item;
            const uri = resource.uri ?? resource.path;
            if (typeof uri === "string")
                outputs.push({ type: "artifact", uri, mimeType: typeof resource.mimeType === "string" ? resource.mimeType : undefined });
        }
    }
    return outputs.length ? outputs : undefined;
}

export function findMcpServerName(servers: readonly McpSpec[], toolName?: string | null): string | undefined {
    if (!toolName) return undefined;
    return servers.find(server => toolName.startsWith("mcp__" + server.name + "__"))?.name;
}

export function isAllowed(decision: Decision): boolean {
    return decision === "allowOnce" || decision === "allowAlways";
}

export function planStatus(status: string): PlanStep["status"] {
    if (status === "completed") return status;
    return status === "in_progress" || status === "inProgress" ? "inProgress" : "pending";
}

export async function withTimeout<T>(task: Promise<T>, delay: number, message: string, signal?: AbortSignal): Promise<T> {
    const deadline = Promise.withResolvers<never>();
    const abort = () => deadline.reject(signal?.reason);
    const timeout = setTimeout(() => deadline.reject(new Error(message)), delay);
    try {
        if (signal?.aborted) abort();
        else signal?.addEventListener("abort", abort);
        return await Promise.race([task, deadline.promise]);
    } finally {
        signal?.removeEventListener("abort", abort);
        clearTimeout(timeout);
    }
}
