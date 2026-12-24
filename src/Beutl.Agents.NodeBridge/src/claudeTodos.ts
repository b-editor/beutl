import { type PlanStep, planStatus, record } from "./protocol.js";

// Claude Code keeps its list of what is to do with these. The list shows as the plan of the turn, so the calls have no rows of
// their own, and they need no permission.
export const todoTools = new Set(["TaskCreate", "TaskUpdate", "TaskList", "TaskGet", "TodoWrite"]);

// What is to do in a session. It goes on from turn to turn, and when the CLI starts anew.
export class ClaudeTodos {
    // By the ID that the CLI gives each. What was done for an earlier plan is only shown again once a call takes it up.
    private readonly todos = new Map<string, PlanStep & { isPast?: boolean }>();

    get steps(): PlanStep[] {
        return [...this.todos.values()].filter(todo => !todo.isPast).map(({ text, status }) => ({ text, status }));
    }

    // A list that is all done was the plan of earlier turns.
    beginTurn(): void {
        if (this.steps.every(step => step.status === "completed"))
            for (const todo of this.todos.values()) todo.isPast = true;
    }

    // Takes what a call has done, and returns whether the plan is another one now. A subagent works on the same tasks, but its
    // calls come without an output. What it writes with TodoWrite is a list of its own.
    accept(tool: string, isSubagent: boolean, input: Record<string, unknown> = {}, output: Record<string, unknown> = {}): boolean {
        const before = JSON.stringify(this.steps);
        if (tool === "TodoWrite") {
            if (isSubagent || !Array.isArray(input.todos)) return false;
            this.todos.clear();
            for (const [index, todo] of input.todos.entries())
                if (typeof todo?.content === "string") this.todos.set(String(index), { text: todo.content, status: planStatus(todo.status) });
        } else if (tool === "TaskUpdate") {
            // The CLI also takes the ID by other names, and answers with the one it found.
            if (output.success !== false)
                this.update(output.taskId ?? input.taskId ?? input.id ?? input.task_id, input.subject, input.status);
        } else {
            for (const task of Array.isArray(output.tasks) ? output.tasks : [output.task])
                this.update(record(task)?.id, record(task)?.subject, record(task)?.status);
        }
        return JSON.stringify(this.steps) !== before;
    }

    private update(id: unknown, text: unknown, status: unknown): void {
        if (typeof id !== "string") return;
        const known = this.todos.get(id);
        const step = { text: typeof text === "string" ? text : known?.text,
            status: typeof status === "string" ? planStatus(status) : known?.status ?? "pending" };
        if (status === "deleted")
            this.todos.delete(id);
        else if (step.text !== undefined)
            // The CLI also lists what earlier plans have finished.
            this.todos.set(id, { text: step.text, status: step.status, isPast: step.status === "completed" && (known?.isPast ?? true) });
    }
}
