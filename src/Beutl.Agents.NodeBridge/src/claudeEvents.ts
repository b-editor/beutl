import { type SDKMessage } from "@anthropic-ai/claude-agent-sdk/core";
import { type ClaudeTodos, todoTools } from "./claudeTodos.js";
import { type AdapterHost, type BackgroundCall, type TimelineEvent, type Turn, contentOutputs, record } from "./protocol.js";

// The background tasks that work as a part of the turn: they use Beutl's tools and ask for approvals. A shell command runs by
// itself, which includes a Monitor, and may never end, as a server.
const agentTasks = new Set(["local_agent", "local_workflow", "mcp_task"]);
const agentCalls = new Set(["Agent", "Task"]);

export function fallbackContextWindow(model?: string): number {
    return /\[1m\]|(?:opus|sonnet)-4-[6-9]\b|(?:opus|sonnet|fable|mythos)-5\b|haiku-5-5\b|mythos-preview/i.test(model ?? "")
        ? 1_000_000 : 200_000;
}

export function claudeTokenUsage(usage?: { input_tokens?: number; output_tokens?: number;
    cache_read_input_tokens?: number | null; cache_creation_input_tokens?: number | null }) {
    const cachedInputTokens = usage?.cache_read_input_tokens ?? undefined;
    // Fresh input, cache reads, and cache writes all occupy the context window.
    const inputTokens = usage?.input_tokens === undefined ? undefined
        : usage.input_tokens + (cachedInputTokens ?? 0) + (usage.cache_creation_input_tokens ?? 0);
    return { inputTokens, outputTokens: usage?.output_tokens, cachedInputTokens };
}

export interface StreamedTextBlock {
    readonly streamIndex?: number;
    readonly messageId: string;
    text: string;
    completed: boolean;
}

interface Call {
    // The turn that made it, which can end before the call's work in the background does.
    turnId?: string;
    toolName: string;
    title?: string;
    parentToolCallId?: string;
    background: boolean;
    asynchronous: boolean;
}

// What the messages of one run of the CLI, over all its turns, mean for Beutl's timeline.
export class ClaudeEvents {
    model?: string;
    private turn?: Turn;
    private onManualCompact?: () => void;
    private readonly messageIds = new Map<string | null, string>();
    private readonly textBlocks = new Map<string, StreamedTextBlock[]>();
    private readonly calls = new Map<string, Call>();
    private readonly describedCalls = new Set<string>();
    private readonly todoCalls = new Map<string, { tool: string; input?: Record<string, unknown> }>();
    private readonly tasks = new Map<string, string>();
    private readonly finishedTasks = new Set<string>();
    // The background tasks that the CLI last listed.
    private liveTasks = new Set<string>();
    hasRunningAgents = false;

    constructor(private readonly host: AdapterHost, private readonly todos: ClaudeTodos,
        private readonly contextWindow: (model?: string) => number) {}

    beginTurn(turn: Turn, onManualCompact?: () => void): void {
        this.turn = turn;
        this.onManualCompact = onManualCompact;
        this.todos.beginTurn();
    }

    // Forgets the turn's messages and calls, but for the commands that it leaves in the background.
    endTurn(): void {
        this.turn = undefined;
        this.onManualCompact = undefined;
        this.messageIds.clear();
        this.textBlocks.clear();
        const kept = new Set(this.runningCommands.map(command => command.toolCallId));
        for (const [taskId, id] of this.tasks) {
            if (!kept.has(id)) this.tasks.delete(taskId);
        }
        for (const id of this.calls.keys()) {
            if (!kept.has(id)) this.calls.delete(id);
        }
        this.describedCalls.clear();
        this.todoCalls.clear();
        this.finishedTasks.clear();
    }

    get runningCommands(): BackgroundCall[] {
        return [...new Set(this.tasks.values())].flatMap(toolCallId => {
            const call = this.calls.get(toolCallId);
            return call?.background && call.turnId && !this.finishedTasks.has(toolCallId) ? [{ turnId: call.turnId, toolCallId }] : [];
        });
    }

    // Says that the subagents work while the main agent has nothing to do.
    waitForAgents(): void {
        this.turn?.emit({ type: "turnPhaseChanged", phase: "runningTool", toolName: "Agent" });
    }

    // The commands end with the CLI.
    abandonCommands(): void {
        for (const { toolCallId } of this.runningCommands) this.finishTask(toolCallId, "cancelled");
        this.hasRunningAgents = false;
    }

    private finishTask(toolCallId: string, status: "completed" | "failed" | "cancelled", summary?: string): void {
        this.finishedTasks.add(toolCallId);
        this.emit({ type: "toolCallCompleted", toolCallId, parentToolCallId: this.calls.get(toolCallId)?.parentToolCallId,
            status, outputs: contentOutputs(summary) }, toolCallId);
    }

    // What a call does is told in the turn that made it, even after that turn has ended.
    private emit(event: TimelineEvent, callId?: string | null): void {
        const turnId = callId ? this.calls.get(callId)?.turnId : undefined;
        if (turnId && turnId !== this.turn?.request.turnId) this.host.publishLate(event, turnId);
        else this.turn?.emit(event);
    }

    private reportContext(usage: Parameters<typeof claudeTokenUsage>[0], model?: string): void {
        this.model = model || this.model;
        const counts = claudeTokenUsage(usage);
        if (this.onManualCompact || counts.inputTokens === undefined) return;
        this.turn?.reportContextUsage({ ...counts, usedTokens: counts.inputTokens + (counts.outputTokens ?? 0),
            contextWindowTokens: this.contextWindow(this.model) });
    }

    runningTaskId(toolCallId: string): string | undefined {
        if (this.finishedTasks.has(toolCallId)) return undefined;
        for (const [taskId, callId] of this.tasks) {
            if (callId === toolCallId) return taskId;
        }
        return undefined;
    }

    accept(message: SDKMessage): void {
        if (message.type === "stream_event") {
            const { event, parent_tool_use_id: parent } = message;
            const parentToolCallId = parent ?? undefined;
            if (event.type === "message_start") {
                this.messageIds.set(parent, event.message.id);
                if (!parent) this.reportContext(event.message.usage, event.message.model);
            } else if (event.type === "content_block_delta") {
                if (event.delta.type === "text_delta") {
                    const id = this.messageIds.get(parent) ?? "";
                    const block = this.streamTextBlock(parent, id, event.index);
                    block.text += event.delta.text;
                    this.emit({ type: "assistantTextDelta", text: event.delta.text, messageId: block.messageId, parentToolCallId }, parent);
                } else if (event.delta.type === "thinking_delta")
                    this.emit({ type: "reasoningDelta", text: event.delta.thinking, parentToolCallId }, parent);
            }
        } else if (message.type === "assistant") {
            // The CLI's own words for a limit that ends the turn, which its failure repeats.
            if (message.error === "rate_limit") return;
            const parent = message.parent_tool_use_id;
            if (!parent) this.reportContext(message.message.usage, message.message.model);
            const parentToolCallId = parent ?? undefined;
            for (const block of message.message.content) {
                if (block.type === "text") {
                    const messageId = this.completeTextBlock(parent, message.message.id, block.text);
                    this.emit({ type: "assistantMessageCompleted", text: block.text, messageId, parentToolCallId }, parent);
                }
                if (block.type !== "tool_use" || this.describedCalls.has(block.id)) continue;
                this.describedCalls.add(block.id);
                const input = record(block.input);
                if (todoTools.has(block.name)) {
                    this.todoCalls.set(block.id, { tool: block.name, input });
                    continue;
                }
                const role = typeof input?.subagent_type === "string" ? input.subagent_type : undefined;
                const description = typeof input?.description === "string" ? input.description : undefined;
                const subagent = agentCalls.has(block.name) ? { role, description } : undefined;
                const background = (block.name === "Bash" || block.name === "PowerShell") && input?.run_in_background === true;
                const task = (block.name === "TaskOutput" || block.name === "TaskStop") && typeof input?.task_id === "string"
                    ? this.callOfThisTurn(input.task_id) : undefined;
                const callParent = parentToolCallId ?? task ?? this.calls.get(block.id)?.parentToolCallId;
                this.describeCall(block.id, block.name, callParent, background, input?.run_in_background === true, subagent,
                    typeof input?.command === "string" ? input.command : description, block.input);
            }
        } else if (message.type === "user" && Array.isArray(message.message.content)) {
            for (const block of message.message.content) {
                if (block.type !== "tool_result") continue;
                const todoCall = this.todoCalls.get(block.tool_use_id);
                if (todoCall) {
                    if (!block.is_error && this.todos.accept(todoCall.tool, message.parent_tool_use_id !== null, todoCall.input,
                        record(message.tool_use_result)))
                        this.turn?.emit({ type: "planUpdated", steps: this.todos.steps });
                    continue;
                }
                const call = this.calls.get(block.tool_use_id);
                const parentToolCallId = message.parent_tool_use_id ?? call?.parentToolCallId;
                if (this.finishedTasks.has(block.tool_use_id)) continue;
                if (call?.asynchronous && !block.is_error) {
                    this.emit({ type: "toolCallUpdated", toolCallId: block.tool_use_id, status: "running", parentToolCallId,
                        message: contentOutputs(block.content)?.find(output => output.type === "text")?.text }, block.tool_use_id);
                    continue;
                }
                this.emit({
                    type: "toolCallCompleted", toolCallId: block.tool_use_id,
                    status: block.is_error ? "failed" : "completed", outputs: contentOutputs(block.content), parentToolCallId,
                }, block.tool_use_id);
            }
        } else if (message.type === "tool_progress") {
            this.emit({ type: "toolCallUpdated", toolCallId: message.tool_use_id, status: "running",
                parentToolCallId: message.parent_tool_use_id ?? undefined }, message.tool_use_id);
        } else if (message.type === "system") {
            if (message.subtype === "status" && message.status === "compacting")
                this.turn?.emit({ type: "turnPhaseChanged", phase: "compacting" });
            else if (message.subtype === "compact_boundary") {
                if (message.compact_metadata.trigger === "manual") this.onManualCompact?.();
                this.turn?.reportContextUsage({ contextWindowTokens: this.contextWindow(this.model) });
                this.turn?.emit({ type: "contextCompacted" });
                this.turn?.emit({ type: "turnPhaseChanged", phase: "thinking" });
            } else if (message.subtype === "status" && message.status === null)
                this.turn?.emit({ type: "turnPhaseChanged", phase: "thinking" });
            else if (message.subtype === "api_retry")
                this.turn?.emit({ type: "turnPhaseChanged", phase: "retrying" });
            this.acceptTask(message);
        }
    }

    // A call about a task of an earlier turn shows in the turn that makes it.
    private callOfThisTurn(taskId: string): string | undefined {
        const id = this.tasks.get(taskId);
        return id && this.calls.get(id)?.turnId === this.turn?.request.turnId ? id : undefined;
    }

    private textBucketKey(parent: string | null, messageId: string): string {
        return `${parent ?? ""}\0${messageId}`;
    }

    private streamTextBlock(parent: string | null, messageId: string, streamIndex: number): StreamedTextBlock {
        const key = this.textBucketKey(parent, messageId);
        let blocks = this.textBlocks.get(key);
        if (!blocks) this.textBlocks.set(key, blocks = []);
        let block = blocks.find(candidate => candidate.streamIndex === streamIndex && !candidate.completed);
        if (!block) {
            const prefix = messageId || "stream";
            block = { streamIndex, messageId: `${prefix}:text:${blocks.length}`, text: "", completed: false };
            blocks.push(block);
        }
        return block;
    }

    private completeTextBlock(parent: string | null, messageId: string, text: string): string {
        const key = this.textBucketKey(parent, messageId);
        let blocks = this.textBlocks.get(key);
        if (!blocks && messageId) {
            const fallbackKey = this.textBucketKey(parent, "");
            const fallback = this.textBlocks.get(fallbackKey);
            if (fallback?.some(candidate => !candidate.completed)) {
                blocks = fallback;
                this.textBlocks.set(key, blocks);
                this.textBlocks.delete(fallbackKey);
            }
        }
        if (!blocks) this.textBlocks.set(key, blocks = []);

        // Claude Code can emit one `assistant` event per content block (so content array index is 0)
        // even when `stream_event` used a higher block index after a thinking/tool_use block.
        const matched = blocks.find(candidate => !candidate.completed && candidate.text === text)
            ?? blocks.find(candidate => !candidate.completed)
            ?? blocks.find(candidate => candidate.completed && candidate.text === text);
        if (matched) {
            matched.text = text;
            matched.completed = true;
            return matched.messageId;
        }

        const prefix = messageId || "assistant";
        const created: StreamedTextBlock = { messageId: `${prefix}:text:${blocks.length}`, text, completed: true };
        blocks.push(created);
        return created.messageId;
    }

    private describeCall(toolCallId: string, toolName: string, parentToolCallId: string | undefined, background: boolean,
        asynchronous: boolean, subagent?: { role?: string; description?: string }, title?: string, input?: unknown): void {
        const previous = this.calls.get(toolCallId);
        const turnId = previous?.turnId ?? (parentToolCallId ? this.calls.get(parentToolCallId)?.turnId : undefined)
            ?? this.turn?.request.turnId;
        this.calls.set(toolCallId, { turnId, toolName, title, parentToolCallId, background: background || previous?.background === true,
            asynchronous: asynchronous || previous?.asynchronous === true });
        this.emit({ type: "toolCallStarted", toolCallId, toolName, parentToolCallId, input, subagent,
            isBackground: background || undefined, backgroundTitle: background ? title : undefined }, toolCallId);
    }

    private acceptTask(message: Extract<SDKMessage, { type: "system" }>): void {
        if (message.subtype === "task_started") {
            const subagent = message.task_type === "local_agent" || message.subagent_type !== undefined;
            const shell = message.task_type === "local_bash";
            if (message.ambient || (!subagent && !shell)) return;
            const id = message.tool_use_id ?? message.task_id;
            const background = shell && message.is_backgrounded !== false;
            this.tasks.set(message.task_id, id);
            this.finishedTasks.delete(id);
            const previous = this.calls.get(id);
            if (!previous || (background && !previous.background)) {
                const parent = previous?.parentToolCallId ?? (message.parent_task_id ? this.tasks.get(message.parent_task_id) : undefined);
                this.describeCall(id, subagent ? "Agent" : "Bash", parent, background, message.is_backgrounded === true || background,
                    subagent ? { role: message.subagent_type, description: message.description } : undefined, message.description,
                    message.prompt);
            } else if (message.is_backgrounded) {
                previous.asynchronous = true;
            }
        } else if (message.subtype === "task_progress" || message.subtype === "task_notification") {
            const toolCallId = this.tasks.get(message.task_id) ?? message.tool_use_id;
            if (!toolCallId || !this.calls.has(toolCallId)) return;
            if (message.subtype === "task_progress" && !this.finishedTasks.has(toolCallId)) {
                this.emit({ type: "toolCallUpdated", toolCallId, status: "running",
                    parentToolCallId: this.calls.get(toolCallId)?.parentToolCallId,
                    message: message.summary ?? message.last_tool_name }, toolCallId);
            } else if (message.subtype === "task_notification") {
                this.finishTask(toolCallId, message.status === "stopped" ? "cancelled" : message.status, message.summary);
            }
        } else if (message.subtype === "task_updated" && message.patch.is_backgrounded) {
            // A command that ran in the foreground goes on in the background, as when a message comes in meanwhile.
            const toolCallId = this.tasks.get(message.task_id);
            const call = toolCallId ? this.calls.get(toolCallId) : undefined;
            if (toolCallId && call && !call.background && !agentCalls.has(call.toolName))
                this.describeCall(toolCallId, call.toolName, call.parentToolCallId, true, true, undefined, call.title);
        } else if (message.subtype === "background_tasks_changed") {
            const live = new Set(message.tasks.map(task => task.task_id));
            // A command can leave the list without a word of its own.
            for (const taskId of this.liveTasks) {
                const toolCallId = live.has(taskId) ? undefined : this.tasks.get(taskId);
                if (toolCallId && this.calls.get(toolCallId)?.background && !this.finishedTasks.has(toolCallId))
                    this.finishTask(toolCallId, "cancelled");
            }
            this.liveTasks = live;
            this.hasRunningAgents = message.tasks.some(task => !task.ambient && agentTasks.has(task.task_type));
        }
    }
}
