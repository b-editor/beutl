import { USAGE_LIMIT_ERROR_PREFIXES, type Query, type SDKMessage, type SDKRateLimitInfo, type SDKUserMessage } from "@anthropic-ai/claude-agent-sdk/core";
import { randomUUID } from "node:crypto";
import { ClaudeEvents, claudeTokenUsage, fallbackContextWindow } from "./claudeEvents.js";
import { type ClaudeTodos } from "./claudeTodos.js";
import { type ProviderProcess } from "./process.js";
import { type AdapterHost, type BackgroundStopResult, type Turn, type TurnResult, type TurnUsage, errorMessage, withTimeout } from "./protocol.js";

type ResultMessage = Extract<SDKMessage, { type: "result" }>;
type InitMessage = Extract<SDKMessage, { type: "system"; subtype: "init" }>;

// How long a turn waits, once its last subagent has ended, for the CLI to go on with what the subagent found.
const settleDelay = 2000;

// How long the CLI may take to go on by itself after a command in the background has ended. It does so at once.
const goOnDelay = 1000;

export interface ClaudeConnectionOwner {
    readonly host: AdapterHost;
    readonly effectiveWindows: Map<string, number>;
    readonly contextWindows: Map<string, number>;
    readonly todos: ClaudeTodos;
    saveSession(id: string): void;
    saveEntry(id: string): void;
    sessionStarted(messages: Query, message: InitMessage): Promise<void>;
    commandsChanged(message: Extract<SDKMessage, { type: "system"; subtype: "commands_changed" }>): void;
    limitChanged(limit: SDKRateLimitInfo): void;
    connectionEnded(connection: ClaudeConnection): void;
}

// One run of Claude Code, which stays open between turns. The commands that a turn left in the background go on in it, and
// when one ends, the CLI goes on by itself.
export class ClaudeConnection {
    readonly input = new ClaudeInput();
    readonly messages: Query;
    process?: ProviderProcess;
    canBypassPermissions = false;
    // Whether the CLI allows calls by itself that the user allowed for the session, and whether they have to be asked again.
    hasGrants = false;
    ignoresGrants = false;
    private readonly events: ClaudeEvents;
    // What is not handled yet. What the CLI does by itself waits here until a turn takes it.
    private readonly pending: SDKMessage[] = [];
    private handling?: Promise<void>;
    private waiting = false;
    private running?: RunningTurn;
    private lastTurnId?: string;
    private nextTurn = Promise.withResolvers<Turn>();
    private settling?: NodeJS.Timeout;
    // Whether the CLI may go on by itself in a moment, once a command has ended, or the turn that it ended in.
    private mayGoOn = false;
    private idling?: NodeJS.Timeout;
    private published = JSON.stringify([[], false, false]);
    private ended = false;

    constructor(private readonly owner: ClaudeConnectionOwner, start: (connection: ClaudeConnection) => Query) {
        this.events = new ClaudeEvents(owner.host, owner.todos, model => this.contextWindow(model));
        this.messages = start(this);
        void this.read();
    }

    // Whether the CLI does something by itself that no turn has taken yet.
    get waitsForTurn(): boolean { return this.waiting; }

    get hasRunningWork(): boolean { return this.waiting || this.events.runningCommands.length > 0; }

    get turn(): Turn | undefined { return this.running?.turn; }

    // The turn under way, or the next one. A tool that the CLI uses by itself waits for it, so that Beutl knows whose edits
    // it makes and whom to ask.
    whenTurn(): Promise<Turn> {
        return this.running ? Promise.resolve(this.running.turn) : this.nextTurn.promise;
    }

    // Without content, the turn takes what the CLI does by itself.
    async run(turn: Turn, content?: string, onManualCompact?: () => void): Promise<TurnResult> {
        const running = this.running = new RunningTurn(turn, onManualCompact !== undefined);
        this.events.beginTurn(turn, onManualCompact);
        if (content !== undefined) running.expect(this.input.push(content));
        else turn.reportUsage({ model: this.events.model });
        this.nextTurn.resolve(turn);
        this.waiting = false;
        this.publishWork();
        this.handle().catch(error => this.end(errorMessage(error)));
        return await running.finished.promise;
    }

    steer(turn: Turn, content: string): boolean {
        const running = this.running;
        if (running?.turn !== turn || this.ended) return false;
        // The turn goes on with it, whatever it had come to.
        this.unsettle();
        running.expect(this.input.push(content, true));
        return true;
    }

    async stopTask(toolCallId: string): Promise<BackgroundStopResult> {
        if (this.ended) return "unavailable";
        if (typeof this.messages.stopTask !== "function") return "unsupported";
        const taskId = this.events.runningTaskId(toolCallId);
        if (!taskId) return "unavailable";
        await withTimeout(this.messages.stopTask(taskId), 5000, "Claude Code did not acknowledge the stop request.");
        return "requested";
    }

    // Ends the turn under way and its subagents. The commands in the background go on, as each can be stopped by itself.
    // Returns whether the connection can go on too.
    async cancel(): Promise<boolean> {
        const running = this.running;
        if (!running) return !this.ended;
        this.input.discard();
        const receipt = await this.messages.interrupt();
        // A message that is still queued would run now.
        if (!receipt || receipt.still_queued.length > 0) return false;
        // While only subagents worked, there was no turn of the CLI's to interrupt, so no result comes.
        if (running.idleResult) this.finish({ status: "cancelled" });
        await running.finished.promise;
        return !this.ended;
    }

    // The CLI saves its session as it leaves, and is stopped if that takes longer than the grace period.
    async close(gracePeriod: number): Promise<void> {
        this.input.close();
        this.messages.close();
        if (this.process) {
            await withTimeout(this.process.closed, gracePeriod, "Claude Code did not exit after closing the query.").catch(() => {});
            await this.process.stop();
        }
        await this.end("Claude Code was closed.");
    }

    private async read(): Promise<void> {
        let failure = "Claude Code ended without a result.";
        try {
            for await (const message of this.messages) {
                this.pending.push(message);
                await this.handle();
            }
            // A turn that began meanwhile may still handle what came before.
            await this.handling;
        } catch (error) {
            failure = errorMessage(error);
        }
        await this.end(failure);
    }

    private async end(failure: string): Promise<void> {
        if (this.ended) return;
        this.ended = true;
        this.waiting = false;
        this.owner.connectionEnded(this);
        this.events.abandonCommands();
        this.publishWork();
        if (!this.running) return;
        const stderr = this.running.turn.signal.aborted ? "" : await this.process?.readRecentStderr() ?? "";
        this.finish(this.running.turn.signal.aborted ? { status: "cancelled" }
            : { status: "failed", error: combineStderr(failure, stderr) });
    }

    private handle(): Promise<void> {
        return this.handling ??= this.handlePending();
    }

    private async handlePending(): Promise<void> {
        // Not before the caller has kept this promise.
        await Promise.resolve();
        try {
            for (let message; !this.ended && (message = this.pending[0]) !== undefined;) {
                if (!this.running && (isMainTurn(message) || (message.type === "system" && message.subtype === "init"))) {
                    this.waiting = true;
                    this.publishWork();
                    return;
                }
                this.pending.shift();
                await this.accept(message);
            }
        } finally {
            this.handling = undefined;
        }
    }

    private async accept(message: SDKMessage): Promise<void> {
        if (message.type === "result") {
            await this.acceptResult(message);
            return;
        }
        if (message.type === "system" && message.subtype === "init") {
            this.owner.saveSession(message.session_id);
            this.events.model = message.model ?? this.events.model;
            this.running?.turn.reportUsage({ model: message.model });
            await this.owner.sessionStarted(this.messages, message);
        } else if (message.type === "system" && message.subtype === "commands_changed") {
            this.owner.commandsChanged(message);
        } else if (message.type === "rate_limit_event") {
            this.owner.limitChanged(message.rate_limit_info);
        } else if (message.type === "prompt_suggestion" && this.lastTurnId) {
            this.owner.host.publishLate({ type: "nextMessagePredicted", text: message.suggestion }, this.lastTurnId);
        }
        if (startsMainTurn(message)) this.unsettle();
        if ((message.type === "assistant" || message.type === "user") && !message.parent_tool_use_id && message.uuid)
            this.owner.saveEntry(message.uuid);
        this.events.accept(message);
        if (message.type !== "system") return;
        this.publishWork();
        if (this.running?.idleResult && !this.events.hasRunningAgents) this.settle(this.running);
    }

    private async acceptResult(message: ResultMessage): Promise<void> {
        this.owner.saveSession(message.session_id);
        for (const [model, usage] of Object.entries(message.modelUsage ?? {})) {
            if (usage.contextWindow > 0) this.owner.contextWindows.set(model, usage.contextWindow);
        }
        const running = this.running;
        if (!running) return;
        if (running.turn.signal.aborted) {
            this.finish({ status: "cancelled" });
            return;
        }
        const model = this.events.model ?? Object.keys(message.modelUsage ?? {})[0];
        running.addUsage({ ...claudeTokenUsage(message.usage), model });
        // The CLI answers a message that came in between in a turn of its own.
        if (!running.answers(message)) return;
        const result = await this.readResult(message, running, model);
        if (this.running !== running) return;
        if (running.turn.signal.aborted) {
            this.finish({ status: "cancelled" });
            return;
        }
        // A steer may have arrived while the context query was pending.
        if (running.hasUnansweredInput) return;
        // Its subagents edit the scene and ask for approvals, and the CLI goes on when they end.
        if (this.events.hasRunningAgents) {
            running.idleResult = result;
            running.turn.durationMs = undefined;
            this.events.waitForAgents();
        } else {
            this.finish(result);
        }
    }

    private async readResult(message: ResultMessage, running: RunningTurn, model?: string): Promise<TurnResult> {
        if (message.subtype !== "success" || message.is_error) {
            const error = failureText(message);
            return { status: "failed", error: error || message.subtype,
                isUsageLimit: USAGE_LIMIT_ERROR_PREFIXES.some(prefix => error.startsWith(prefix)) };
        }
        const { turn } = running;
        // The session may compact well before the model's advertised window.
        const current = typeof this.messages.getContextUsage === "function"
            ? await withTimeout(this.messages.getContextUsage({ detail: "summary" }), 1800,
                "Claude Code did not report context usage.", turn.signal).catch(() => undefined)
            : undefined;
        if (turn.signal.aborted) return { status: "cancelled" };
        const effective = current && Number.isSafeInteger(current.maxTokens) && current.maxTokens > 0
            ? current.maxTokens : undefined;
        if (model && effective) this.owner.effectiveWindows.set(model, effective);
        const contextWindowTokens = effective ?? this.contextWindow(model);
        if (turn.contextUsage) {
            const usage = turn.contextUsage;
            // Only a compaction boundary lacks the last request's counts.
            turn.reportContextUsage(current && usage.usedTokens === undefined
                ? { ...claudeTokenUsage(current.apiUsage ?? undefined), usedTokens: current.totalTokens, contextWindowTokens }
                : { ...usage, contextWindowTokens });
        } else if (!running.isManualCompact && (message.num_turns === 1 || message.num_turns === undefined)) {
            // Of this turn. The totals by model cover the whole session.
            const counts = claudeTokenUsage(message.usage);
            if (counts.inputTokens !== undefined)
                turn.reportContextUsage({ ...counts, usedTokens: counts.inputTokens + (counts.outputTokens ?? 0), contextWindowTokens });
        }
        turn.reportUsage(running.usage);
        // Of the CLI's last turn alone, which is the whole one only when it needed no other.
        turn.durationMs = running.results === 1 ? message.duration_ms : undefined;
        return { status: "completed" };
    }

    private settle(running: RunningTurn): void {
        this.settling ??= setTimeout(() => {
            this.settling = undefined;
            if (this.running === running && running.idleResult && !this.events.hasRunningAgents) this.finish(running.idleResult);
        }, settleDelay);
    }

    private unsettle(): void {
        clearTimeout(this.settling);
        this.settling = undefined;
        if (this.running) this.running.idleResult = undefined;
    }

    private finish(result: TurnResult): void {
        const running = this.running;
        if (!running) return;
        this.unsettle();
        this.lastTurnId = running.turn.request.turnId;
        this.running = undefined;
        this.nextTurn = Promise.withResolvers<Turn>();
        this.events.endTurn();
        this.publishWork();
        running.finished.resolve(result);
    }

    private publishWork(): void {
        const running = this.events.runningCommands;
        const hasWork = running.length > 0 || this.waiting;
        clearTimeout(this.idling);
        if (hasWork || this.ended) {
            this.mayGoOn = !this.ended;
        } else if (this.mayGoOn && !this.running) {
            this.idling = setTimeout(() => {
                this.mayGoOn = false;
                this.publishWork();
            }, goOnDelay);
        }
        const state = JSON.stringify([running, this.waiting, this.mayGoOn]);
        if (state === this.published) return;
        this.published = state;
        this.owner.host.publishBackgroundWork(running, this.waiting, this.mayGoOn);
    }

    private contextWindow(model?: string): number {
        return this.owner.effectiveWindows.get(model ?? "")
            ?? this.owner.contextWindows.get(model ?? "") ?? fallbackContextWindow(model);
    }
}

// A turn of Beutl's under way. The CLI can take several of its own for it: one more for each message that is sent meanwhile,
// and for each subagent that ends.
class RunningTurn {
    readonly finished = Promise.withResolvers<TurnResult>();
    usage: TurnUsage = {};
    results = 0;
    // What the CLI's last turn came to, while only subagents work on.
    idleResult?: TurnResult;
    private readonly unanswered = new Set<string>();

    constructor(readonly turn: Turn, readonly isManualCompact: boolean) {}

    get hasUnansweredInput(): boolean { return this.unanswered.size > 0; }

    expect(messageId: string): void {
        this.unanswered.add(messageId);
    }

    addUsage({ inputTokens, outputTokens, cachedInputTokens, model }: TurnUsage): void {
        const add = (total?: number, count?: number) => count === undefined ? total : (total ?? 0) + count;
        this.results++;
        this.usage = {
            inputTokens: add(this.usage.inputTokens, inputTokens),
            outputTokens: add(this.usage.outputTokens, outputTokens),
            cachedInputTokens: add(this.usage.cachedInputTokens, cachedInputTokens),
            model: model ?? this.usage.model,
        };
    }

    // Whether every message of the turn has been answered.
    answers(result: ResultMessage): boolean {
        const ids = result.user_message_uuids ?? (result.user_message_uuid ? [result.user_message_uuid] : undefined);
        if (ids) {
            for (const id of ids) this.unanswered.delete(id);
        } else if (!result.origin || result.origin.kind === "human") {
            // Older CLIs report a single result without input IDs.
            this.unanswered.clear();
        }
        return !this.hasUnansweredInput;
    }
}

export class ClaudeInput implements AsyncIterable<SDKUserMessage> {
    private readonly queued: SDKUserMessage[] = [];
    private available = Promise.withResolvers<void>();
    private closed = false;

    push(content: string, steer = false): string {
        const uuid = randomUUID();
        this.queued.push({
            type: "user", uuid, message: { role: "user", content }, parent_tool_use_id: null,
            ...(steer && { priority: "now", origin: { kind: "human" } }),
        });
        this.available.resolve();
        return uuid;
    }

    // Drops what the CLI has not been given yet.
    discard(): void {
        this.queued.length = 0;
    }

    async *[Symbol.asyncIterator](): AsyncGenerator<SDKUserMessage> {
        while (!this.closed) {
            const message = this.queued.shift();
            if (message) {
                yield message;
            } else {
                this.available = Promise.withResolvers<void>();
                await this.available.promise;
            }
        }
    }

    close(): void {
        this.closed = true;
        this.queued.length = 0;
        this.available.resolve();
    }
}

// Whether the message is what the main agent does in a turn. Everything else can also come between turns.
function isMainTurn(message: SDKMessage): boolean {
    return message.type === "result"
        || ((message.type === "assistant" || message.type === "stream_event") && !message.parent_tool_use_id);
}

function startsMainTurn(message: SDKMessage): boolean {
    return isMainTurn(message) || (message.type === "system"
        && (message.subtype === "init" || (message.subtype === "status" && message.status === "requesting")));
}

// What a result that is not a success says of itself, which can be nothing.
export function failureText(message: ResultMessage): string {
    return message.subtype === "success" ? message.result : message.errors.join("\n");
}

function combineStderr(message: string, stderr: string): string {
    if (!stderr) return message;
    if (!message) return stderr;
    return message.toLowerCase().includes(stderr.toLowerCase()) ? message : `${message}\n${stderr}`;
}
