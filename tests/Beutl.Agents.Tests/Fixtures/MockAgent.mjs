import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { appendFileSync, existsSync, mkdirSync, readFileSync, realpathSync, writeFileSync } from "node:fs";
import { createInterface } from "node:readline";
import { randomUUID } from "node:crypto";
import { join, resolve } from "node:path";

const [provider, ...args] = process.argv.slice(2);
const lines = createInterface({ input: process.stdin, crlfDelay: Infinity });
const send = value => process.stdout.write(JSON.stringify(value) + "\n");
const mark = value => appendFileSync("mock-agent.log", value + "\n");

function captureMentionPrompt(prompt) {
    if (typeof prompt !== "string" || !prompt.startsWith("Review @Opening @Title @clip.mp4 @Title-text\n")) return false;
    mark("mention-prompt=" + JSON.stringify(prompt));
    return true;
}
const message = (method, params, id) => send({ ...(provider === "acp" ? { jsonrpc: "2.0" } : {}), id, method, params });
const reply = (id, result) => send({ ...(provider === "acp" ? { jsonrpc: "2.0" } : {}), id, result });
let sessionId = provider + "-saved-session";
// How much of its plan the provider has used, in percent, with paid usage on top or without. A test that says nothing of it has
// an account without a plan.
const planReset = 1_800_000_000;
const paysForMore = process.env.BEUTL_MOCK_PLAN?.endsWith("+credits") === true;
let planUsed = process.env.BEUTL_MOCK_PLAN && Number.parseInt(process.env.BEUTL_MOCK_PLAN, 10);
const discovering = process.env.BEUTL_MOCK_MODEL_DISCOVERY === "1";
// What it says to a question that belongs to no thread. How it was asked is noted.
const answer = process.env.BEUTL_MOCK_ANSWER;
let active;
let turnNumber = 0;
let unchecked = false;
let contextMax = 200_000;
let denyClaudeTool = false;
const acpPreview = process.env.BEUTL_MOCK_ACP_PREVIEW;
const acpConfig = [
    { id: "model-id", name: "Model", category: "model", type: "select", currentValue: "draft", options: [
        { group: "edit", name: "Editing", options: [{ value: "draft", name: "Draft" }, { value: "cinema", name: "Cinema" }] },
    ] },
    { id: "effort-id", name: "Effort", category: "thought_level", type: "select", currentValue: "fast", options: [
        { value: "fast", name: "Fast" }, { value: "deep", name: "Deep" },
    ] },
];

function assertMcp(servers) {
    assert.deepEqual(servers.find(server => server.name === "beutl"), {
        name: "beutl", command: "tool-host", args: ["--stdio"], env: [{ name: "PROFILE", value: "test" }],
    });
}

function acp(frame) {
    assert.equal(frame.jsonrpc, "2.0");
    const { method, id, params, result } = frame;
    const update = value => message("session/update", { sessionId, update: value });
    const text = (text, messageId) =>
        update({ sessionUpdate: "agent_message_chunk", content: { type: "text", text }, messageId });
    const readNext = () => {
        const [file] = active.reads;
        if (!file) reply(active.id, { stopReason: "end_turn" });
        else message("session/request_permission", {
            sessionId, toolCall: { toolCallId: "read", title: "Read", kind: "read", locations: [{ path: file }] },
            options: [{ optionId: "allow", name: "Allow", kind: "allow_once" }, { optionId: "deny", name: "Reject", kind: "reject_once" }],
        }, "acp-read");
    };
    const child = (session, value) => message("session/update", { sessionId: session, update: value });
    const ask = (session, toolCallId, requestId) => message("session/request_permission", {
        sessionId: session, toolCall: { toolCallId },
        options: [{ optionId: "allow", name: "Allow", kind: "allow_once" }, { optionId: "deny", name: "Reject", kind: "reject_once" }],
    }, requestId);
    const answered = value => value.outcome.optionId ?? value.outcome.outcome;
    const askNext = () => {
        const [next] = active.asks;
        if (!next) reply(active.id, { stopReason: "end_turn" });
        else ask(...next, "child-ask");
    };
    // Goes once a test has seen what it waits for. It can leave its output open, held by a process of its own that runs
    // until the test stops it.
    const leave = keepOutput => {
        if (keepOutput) {
            const keeper = spawn(process.execPath,
                ["-e", "setInterval(() => require('node:fs').existsSync('keeper-stop') && process.exit(), 20)"],
                { stdio: ["ignore", "inherit", "ignore"], detached: true, windowsHide: true });
            mark("keeper=" + keeper.pid);
        }
        process.exit(1);
    };
    // A script's steps are [session, update] pairs, null for the root session. "$reply" ends the turn there, "$fail" fails
    // it, "$hold" leaves it running, and "$ask" has a session ask for permission. "$exit" and "$leave" have the agent go once
    // the file that they name exists, "$leave" with its output held open.
    const play = steps => {
        let replied = false;
        for (const [session, value] of steps) {
            if (session === "$reply") {
                reply(active.id, { stopReason: value ?? "end_turn" });
                replied = true;
            } else if (session === "$fail") {
                send({ jsonrpc: "2.0", id: active.id, error: { code: -32603, message: "Prompt failed" } });
                replied = true;
            } else if (session === "$hold") replied = true;
            else if (session === "$exit" || session === "$leave") whenFileExists(value, () => leave(session === "$leave"));
            else if (session === "$ask") ask(value, "ask", "script-ask:" + value);
            else child(session ?? sessionId, value);
        }
        if (!replied) reply(active.id, { stopReason: "end_turn" });
    };
    if (id === "child-permission") {
        assert.deepEqual(result, { outcome: { outcome: "selected", optionId: "allow" } });
        reply(active.id, { stopReason: "end_turn" });
        return;
    }
    if (id === "child-ask") {
        mark(`asked ${active.asks.shift().join(" ")}=${answered(result)}`);
        askNext();
        return;
    }
    if (id?.toString().startsWith("script-ask:")) {
        mark(`asked ${id.slice("script-ask:".length)}=${answered(result)}`);
        return;
    }
    // The answer to a child's request that is pending when the turn is cancelled, and to one that comes after.
    if (id === "child-pending") {
        if (!active.cancelled) reply(active.id, { stopReason: "end_turn" });
        return;
    }
    if (id === "child-late") {
        mark("asked after cancel=" + answered(result));
        reply(active.id, { stopReason: "cancelled" });
        return;
    }
    if (id === "acp-read") {
        mark(`read ${active.reads.shift()}=${result.outcome.optionId}`);
        readNext();
        return;
    }
    if (id === "acp-permission" && answer) {
        assert.deepEqual(result, { outcome: { outcome: "selected", optionId: "denied" } });
        update({ sessionUpdate: "subagent_update", sessionId: "helper", title: "Helper" });
        message("session/update", { sessionId: "helper", update: {
            sessionUpdate: "agent_message_chunk", content: { type: "text", text: "Private answer" },
        } });
        text(answer);
        reply(active.id, { stopReason: "end_turn" });
        return;
    }
    if (id === "acp-permission" && active.waitForPermission) {
        assert.deepEqual(result, { outcome: { outcome: "cancelled" } });
        return;
    }
    if (id === "acp-permission") {
        assert.deepEqual(result, { outcome: { outcome: "selected", optionId: "approved-once" } });
        update({
            sessionUpdate: "tool_call_update", toolCallId: "tool-1", status: "completed",
            content: [{ type: "content", content: { type: "image", mimeType: "image/png", data: "aW1hZ2U=" } }],
        });
        reply(active.id, { stopReason: "end_turn" });
        return;
    }
    switch (method) {
        case "initialize":
            assert.equal(params.protocolVersion, 1);
            assert.equal(params.clientInfo.name, "beutl");
            assert.deepEqual(params.clientCapabilities.plan, {});
            if (JSON.stringify(params.clientCapabilities?.subagents) === "{}") mark("subagents enabled");
            process.stderr.write("mock ACP initialized\n");
            mark("acp initialize");
            reply(id, { protocolVersion: 1, agentCapabilities: { loadSession: process.env.BEUTL_MOCK_ACP_NO_LOAD !== "1",
                ...(answer && { sessionCapabilities: { delete: {} } }),
                ...(acpPreview && { sessionCapabilities: { close: {}, ...(acpPreview !== "unsupported" && { options: {} }) } }) } });
            break;
        case "session/options":
            mark(method);
            assert.equal(params.cwd, process.cwd());
            assert.ok(params.sessionId == null);
            if (acpPreview === "method-not-found")
                send({ jsonrpc: "2.0", id, error: { code: -32601, message: "Method not found" } });
            else if (acpPreview === "disconnect")
                process.exit(1);
            else if (acpPreview === "omitted") reply(id, {});
            else if (acpPreview === "empty") reply(id, { configOptions: [] });
            else if (acpPreview === "null") reply(id, { configOptions: null });
            else if (acpPreview === "empty-model-options")
                reply(id, { configOptions: [{ ...acpConfig[0], options: [] }, acpConfig[1]] });
            else if (acpPreview === "empty-model-groups")
                reply(id, { configOptions: [{ ...acpConfig[0], options: [{ group: "edit", name: "Editing", options: [] }] }, acpConfig[1]] });
            else if (acpPreview === "empty-first-model")
                reply(id, { configOptions: [{ ...acpConfig[0], id: "empty-model-id", options: [] }, acpConfig[0], acpConfig[1]] });
            else if (acpPreview === "effort" || acpPreview === "legacy")
                reply(id, { configOptions: [{ ...acpConfig[1], currentValue: "deep" }] });
            else reply(id, { configOptions: acpConfig });
            break;
        case "session/close":
            mark(method);
            assert.equal(params.sessionId, sessionId);
            reply(id, {});
            break;
        case "session/new":
        case "session/load": {
            if (discovering || answer) assert.deepEqual(params.mcpServers, []);
            else assertMcp(params.mcpServers);
            mark(method);
            if (method === "session/load") {
                assert.equal(params.sessionId, sessionId);
                text("replayed history");
                if (process.env.BEUTL_MOCK_ACP_REPLAY_CHILD) {
                    update({ sessionUpdate: "subagent_update", sessionId: "a", title: "Render check", description: "Reviewer",
                        state: { state: "idle", stopReason: "end_turn" } });
                    child("a", { sessionUpdate: "agent_message_chunk", messageId: "a0",
                        content: { type: "text", text: "replayed child" } });
                }
            }
            update({ sessionUpdate: "available_commands_update", availableCommands: [
                { name: "build-plan", description: "Draft an edit plan", input: { hint: "<scene>" } },
            ] });
            reply(id, {
                ...(method === "session/new" ? { sessionId } : {}),
                modes: { currentModeId: "default", availableModes: [{ id: "default", name: "Default" }, { id: "ask", name: "Ask" }] },
                ...(acpPreview === "legacy" ? { models: { currentModelId: "second", availableModels: [
                    { modelId: "first", name: "First" }, { modelId: "second", name: "Second" },
                ] } } : { configOptions: acpConfig }),
            });
            break;
        }
        case "session/set_mode":
            assert.equal(params.modeId, "ask");
            mark(method);
            reply(id, {});
            break;
        case "session/set_config_option": {
            const option = acpConfig.find(option => option.id === params.configId);
            assert.ok(option);
            option.currentValue = params.value;
            mark(option.id + "=" + params.value);
            reply(id, { configOptions: acpConfig });
            break;
        }
        case "session/prompt": {
            assert.equal(discovering, false);
            assert.equal(params.sessionId, sessionId);
            const prompt = params.prompt[0].text;
            active = { id, waitForPermission: prompt === "permission pending" };
            if (answer) {
                mark("asked=" + JSON.stringify(prompt));
                text("Let me look");
                update({ sessionUpdate: "tool_call", toolCallId: "look", title: "Look", kind: "read", status: "pending" });
                message("session/request_permission", { sessionId, toolCall: { toolCallId: "look", title: "Look", kind: "read" }, options: [
                    { optionId: "allowed", name: "Allow", kind: "allow_once" }, { optionId: "denied", name: "Reject", kind: "reject_once" },
                ] }, "acp-permission");
                break;
            }
            if (prompt === "name the session") {
                update({ sessionUpdate: "session_info_update", title: "Kissa Mori opener" });
                update({ sessionUpdate: "session_info_update", _meta: { goal: "Something else" } });
                reply(id, { stopReason: "end_turn" });
                break;
            }
            if (prompt === "phase4 usage") {
                update({ sessionUpdate: "usage_update", used: 80_000, size: 100_000 });
                reply(id, { stopReason: "end_turn", usage: { inputTokens: 75_000, outputTokens: 5_000,
                    totalTokens: 80_000, cachedReadTokens: 28_000 } });
                break;
            }
            if (captureMentionPrompt(prompt)) {
                reply(id, { stopReason: "end_turn" });
                break;
            }
            if (prompt.includes("acp handoff")) {
                mark("acp-handoff=" + JSON.stringify(prompt));
                text("acp handoff reply");
                reply(id, { stopReason: "end_turn" });
                break;
            }
            if (prompt.startsWith("open ")) {
                active.reads = prompt.split("\n")[0].slice(5).split(" ");
                readNext();
                break;
            }
            if (prompt.startsWith("script ")) {
                play(JSON.parse(readFileSync(prompt.slice("script ".length), "utf8")));
                break;
            }
            if (prompt === "child permission") {
                // The parent reads a file that the user sent, which is allowed without asking. A child's call has the same ID.
                update({ sessionUpdate: "tool_call", toolCallId: "call", title: "Read notes", kind: "read",
                    locations: [{ path: "/note.txt" }] });
                update({ sessionUpdate: "subagent_update", sessionId: "helper", title: "Helper", state: { state: "running" } });
                child("helper", { sessionUpdate: "tool_call", toolCallId: "call", title: "Edit clip", name: "mcp__beutl__edit",
                    kind: "edit" });
                child("helper", { sessionUpdate: "tool_call", toolCallId: "look", title: "Look", kind: "read",
                    locations: [{ path: "/note.txt" }] });
                // One that a tool refers to and that says something, but that was never announced.
                update({ sessionUpdate: "tool_call", toolCallId: "other", title: "Other",
                    content: [{ type: "session", sessionId: "phantom" }] });
                child("phantom", { sessionUpdate: "agent_message_chunk", content: { type: "text", text: "Unannounced" } });
                active.asks = [["helper", "call"], ["helper", "call"], ["helper", "look"], ["stranger", "call"], ["phantom", "call"]];
                askNext();
                break;
            }
            if (prompt === "child permission pending") {
                active.childPending = true;
                update({ sessionUpdate: "subagent_update", sessionId: "helper", title: "Helper", state: { state: "running" } });
                ask("helper", "call", "child-pending");
                break;
            }
            if (prompt === "nested") {
                const patch = (sessionId, fields) => update({ sessionUpdate: "subagent_update", sessionId, ...fields });
                const reference = sessionId => ({ type: "session", sessionId });
                const running = { state: "running" };
                const idle = stopReason => ({ state: "idle", stopReason });
                const chunk = text => ({ sessionUpdate: "agent_message_chunk", messageId: "shared", content: { type: "text", text } });
                const a = "child-a", b = "child-b";
                patch(a, { title: "Timing", state: running });
                patch(a, { title: "Timing", state: running });
                update({ sessionUpdate: "tool_call", toolCallId: "same", title: "Review", content: [reference(b)] });
                update({ sessionUpdate: "tool_call_update", toolCallId: "same", content: [reference(a), reference(b)] });
                patch(b, { description: "Layers", _meta: { title: "Layout" }, state: running });
                text("Parent ", "shared");
                child(a, chunk("A"));
                child(b, chunk("B"));
                child(a, { sessionUpdate: "subagent_update", sessionId: "nested", title: "Read layers" });
                for (const session of [a, b]) {
                    child(session, { ...chunk("Think " + session), sessionUpdate: "agent_thought_chunk" });
                    child(session, { sessionUpdate: "tool_call", toolCallId: "same", title: "Read",
                        content: session === a ? [reference("nested")] : [] });
                    child(session, { sessionUpdate: "tool_call_update", toolCallId: "same", status: "completed" });
                }
                child(a, { sessionUpdate: "subagent_update", sessionId: "nested",
                    state: { ...idle("error"), error: { code: -32603, message: "Read failed" } } });
                child(b, { sessionUpdate: "plan", entries: [] });
                update({ sessionUpdate: "session_message", messageId: "mail", content: [chunk("Mail").content] });
                update({ ...chunk("Mail"), sessionUpdate: "session_message_chunk" });
                patch(a, { state: { state: "requires_action" } });
                patch(a, { state: { state: "unknown" } });
                patch(a, { state: running });
                patch(a, { state: null });
                child(a, chunk("Done"));
                patch(a, { state: idle("end_turn") });
                patch(a, { title: null });
                patch(a, { _meta: { backgroundTitle: "Timing" } });
                patch(b, { state: idle("cancelled") });
                text("answer", "shared");
                message("session/request_permission", { sessionId: a, toolCall: { toolCallId: "same" },
                    options: [{ optionId: "allow", name: "Allow", kind: "allow_once" }] }, "child-permission");
                break;
            }
            if (prompt === "metadata") {
                update({ sessionUpdate: "tool_call", toolCallId: "coordinator", title: "Render previews", kind: "other" });
                update({ sessionUpdate: "tool_call", toolCallId: "background", title: "Render frames", kind: "execute", status: "in_progress",
                    rawInput: { command: "render-preview" }, _meta: { parentToolCallId: "coordinator", isBackground: true } });
                update({ sessionUpdate: "tool_call_update", toolCallId: "background", status: "completed", rawOutput: "Finished",
                    _meta: { unrelated: "value" } });
                update({ sessionUpdate: "available_commands_update", availableCommands: [{ name: "render", description: "Render previews" }] });
                reply(id, { stopReason: "end_turn" });
                break;
            }
            if (prompt === "wait" || prompt === "crash") {
                if (prompt === "crash") {
                    const descendant = spawn(process.execPath, ["-e", "setInterval(() => {}, 1000)"], { stdio: "ignore", windowsHide: true });
                    mark("descendant=" + descendant.pid);
                }
                mark("provider=" + process.pid);
                text("waiting");
                break;
            }
            text("hello ", "acp-message");
            text("from ACP", "acp-message");
            update({ sessionUpdate: "agent_thought_chunk", content: { type: "text", text: "thinking" } });
            const items = planId => update({ sessionUpdate: "plan_update", plan: { type: "items", planId,
                entries: [{ content: "Edit " + planId, priority: "high", status: "completed" }] } });
            const markdown = planId => update({ sessionUpdate: "plan_update", plan: { type: "markdown", planId,
                content: "**Review** " + planId, path: "/missing/private-plan.md" } });
            items("a");
            markdown("b");
            markdown("a");
            items("b");
            update({ sessionUpdate: "plan_removed", planId: "a" });
            update({ sessionUpdate: "plan_removed", planId: "unknown" });
            update({ sessionUpdate: "plan", entries: [{ content: "Run a tool", priority: "medium", status: "in_progress" }] });
            update({ sessionUpdate: "tool_call", toolCallId: "tool-1", title: "Edit", name: "mcp__beutl__edit", kind: "edit", status: "in_progress" });
            message("session/request_permission", {
                sessionId,
                toolCall: { toolCallId: "tool-1" },
                options: [{ optionId: "approved-once", name: "Allow", kind: "allow_once" }, { optionId: "denied", name: "Reject", kind: "reject_once" }],
            }, "acp-permission");
            break;
        }
        case "session/delete":
            assert.equal(params.sessionId, sessionId);
            mark(method);
            reply(id, {});
            break;
        case "session/cancel":
            assert.equal(params.sessionId, sessionId);
            mark(method);
            if (active.childPending) {
                active.cancelled = true;
                ask("helper", "call", "child-late");
            } else reply(active.id, { stopReason: "cancelled" });
            break;
        default:
            throw new Error("Unexpected ACP frame " + JSON.stringify(frame));
    }
}

function codex(frame) {
    assert.equal(frame.jsonrpc, undefined);
    const { method, id, params, result } = frame;
    const notify = (method, params) => message(method, { threadId: sessionId, turnId: active.turn.id, ...params });
    if (id === "codex-permission") {
        assert.deepEqual(result, { decision: "acceptForSession" });
        message("item/tool/requestUserInput", {
            threadId: sessionId, turnId: active.turn.id, itemId: "question-item",
            questions: [
                { id: "choice", header: "Value", question: "Choose a value", isOther: false,
                    options: [{ label: "A", description: "First" }, { label: "B", description: "Second" }] },
                { id: "secret", header: "Access", question: "Enter the code", isSecret: true, isOther: true, options: null },
            ],
        }, "codex-question");
        return;
    }
    if (id === "codex-question") {
        assert.deepEqual(result, { answers: { choice: { answers: ["A"] }, secret: { answers: ["mock-code"] } } });
        notify("item/commandExecution/outputDelta", { itemId: "command-item", delta: "out" });
        notify("item/completed", { item: { type: "commandExecution", id: "command-item", status: "completed", aggregatedOutput: "out" } });
        notify("item/completed", { item: { type: "agentMessage", id: "message-item", text: "hello from Codex" } });
        notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
        return;
    }
    switch (method) {
        case "initialize":
            assert.equal(args[0], "app-server");
            assert.ok(args.includes("stdio://"));
            if (!discovering && !answer) {
                assert.ok(args.some(arg => arg.startsWith("mcp_servers.beutl=") && arg.includes('command = "tool-host"')));
            }
            mark("codex initialize");
            reply(id, { userAgent: `beutl/${process.env.BEUTL_MOCK_CODEX_VERSION ?? "0.179.0"} (Mock 1.0)` });
            break;
        case "initialized":
            mark(method);
            break;
        case "thread/start":
        case "thread/resume":
            if (answer) {
                mark("asked in " + JSON.stringify(params));
                reply(id, { thread: { id: sessionId } });
                break;
            }
            assert.equal(discovering, false);
            assert.equal(params.approvalPolicy, "on-request");
            assert.equal(params.sandbox, "workspace-write");
            if (method === "thread/resume") {
                if (params.threadId === "codex-forked-session") sessionId = params.threadId;
                assert.equal(params.threadId, sessionId);
                assert.equal(params.excludeTurns, true);
            }
            mark(method);
            reply(id, { thread: { id: sessionId } });
            break;
        case "thread/fork":
            assert.equal(params.approvalPolicy, "on-request");
            assert.equal(params.sandbox, "workspace-write");
            assert.equal(params.excludeTurns, true);
            mark(`fork ${params.threadId} ${params.lastTurnId}`);
            if (params.lastTurnId === "lost-entry") {
                send({ id, error: { code: -32600, message: "turn not found: lost-entry" } });
                break;
            }
            sessionId = "codex-forked-session";
            reply(id, { thread: { id: sessionId } });
            break;
        case "model/list": {
            assert.equal(params.includeHidden, false);
            const secondPage = params.cursor === "next";
            mark(method);
            if (answer) {
                reply(id, { nextCursor: null, data: ["gpt-6.2-sol", "gpt-6-luna", "gpt-5.6-luna"].map(model => ({ id: model, model })) });
                break;
            }
            const model = secondPage ? "gpt-6.2-astra" : "gpt-6.2-sol";
            reply(id, { nextCursor: secondPage ? null : "next", data: [{
                id: model, model, displayName: secondPage ? "GPT-6.2-Astra" : "GPT-6.2-Sol",
                supportedReasoningEfforts: [{ reasoningEffort: "low" }, { reasoningEffort: "max" }],
                defaultReasoningEffort: "low", isDefault: !secondPage,
            }] });
            break;
        }
        case "skills/list":
            assert.deepEqual(params.cwds, [process.cwd()]);
            mark(method);
            if (process.env.BEUTL_MOCK_UNSUPPORTED_SKILLS === "1") {
                send({ id, error: { code: -32601, message: "Method not found" } });
            } else {
                reply(id, { data: [{ cwd: process.cwd(), skills: [
                    { name: "editing-notes", description: "Follow the scene editing guide", path: resolve("mock-skill/SKILL.md"), scope: "repo", enabled: true },
                    { name: "disabled-skill", description: "Disabled", path: resolve("disabled-skill/SKILL.md"), enabled: false },
                ] }] });
            }
            break;
        case "config/read":
            assert.equal(params.cwd, process.cwd());
            reply(id, { config: { model_reasoning_summary: process.env.BEUTL_MOCK_CODEX_SUMMARY ?? null }, origins: {} });
            break;
        case "account/read":
            if (process.env.BEUTL_MOCK_CODEX_ACCOUNT === "unsupported")
                send({ id, error: { code: -32600, message: "Invalid request: unknown variant 'account/read'" } });
            else
                reply(id, { account: process.env.BEUTL_MOCK_CODEX_ACCOUNT ? { type: process.env.BEUTL_MOCK_CODEX_ACCOUNT } : null, requiresOpenaiAuth: true });
            break;
        case "account/rateLimits/read": {
            if (!planUsed) {
                send({ id, error: { code: -32600, message: "codex account authentication required to read rate limits" } });
                break;
            }
            mark(method);
            const window = (usedPercent, windowDurationMins, days) => ({ usedPercent, windowDurationMins, resetsAt: planReset + days * 86_400 });
            const credits = { hasCredits: paysForMore, unlimited: false, balance: "0" };
            const codex = { limitId: "codex", limitName: null, primary: window(planUsed, 300, 0), secondary: window(31, 10_080, 1), credits };
            const spark = { limitId: "spark", limitName: "Spark", primary: window(4, 10_080, 1), secondary: null, credits };
            reply(id, { ordinaryUsageAllowed: planUsed < 100, rateLimits: codex, rateLimitsByLimitId: { codex, spark } });
            break;
        }
        case "thread/compact/start": {
            assert.equal(params.threadId, sessionId);
            mark(method);
            if (process.env.BEUTL_MOCK_UNSUPPORTED_COMPACT === "1") {
                send({ id, error: { code: -32600, message: "Invalid request: unknown variant 'thread/compact/start'" } });
                break;
            }
            reply(id, {});
            active = { turn: { id: "external-turn-" + ++turnNumber, status: "inProgress" } };
            notify("turn/started", { turn: active.turn });
            const item = { type: "contextCompaction", id: "manual-compaction" };
            notify("item/started", { item });
            notify("item/completed", { item });
            const last = { inputTokens: 40, cachedInputTokens: 10, outputTokens: 10, totalTokens: 50 };
            notify("thread/tokenUsage/updated", { tokenUsage: { total: last, last, modelContextWindow: 250_000 } });
            notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
            break;
        }
        case "turn/start": {
            assert.equal(params.threadId, sessionId);
            if (answer) {
                mark("asked=" + JSON.stringify(params));
                active = { turn: { id: "external-turn-" + ++turnNumber, status: "inProgress" } };
                reply(id, { turn: active.turn });
                notify("item/completed", { item: { type: "agentMessage", id: "message-item", text: answer } });
                notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
                break;
            }
            assert.equal(params.approvalPolicy, "on-request");
            assert.deepEqual(params.sandboxPolicy, {
                type: "workspaceWrite", writableRoots: [], networkAccess: false,
                excludeTmpdirEnvVar: true, excludeSlashTmp: true,
            });
            assert.equal(params.input[0].type, "text");
            assert.deepEqual(params.input[0].text_elements, []);
            if (params.effort) mark("codex effort=" + params.effort);
            mark("codex summary=" + (params.summary ?? "not asked for"));
            active = { turn: { id: "external-turn-" + ++turnNumber, status: "inProgress" } };
            notify("turn/started", { turn: active.turn });
            reply(id, { turn: active.turn });
            if (params.input[0].text === "limit reached") {
                planUsed = 100;
                const error = { message: "You've hit your usage limit.", codexErrorInfo: "usageLimitExceeded" };
                notify("error", { error, willRetry: false });
                notify("turn/completed", { turn: { ...active.turn, status: "failed", error } });
                break;
            }
            if (params.input[0].text === "phase3 metrics") {
                const item = { type: "contextCompaction", id: "compaction-" + turnNumber };
                notify("item/started", { item });
                notify("item/completed", { item });
                notify("thread/compacted", {});
                notify("error", { error: { message: "Reconnecting" }, willRetry: true });
                notify("model/rerouted", { toModel: "gpt-6.2-sol" });
                const previousTurns = turnNumber - 1;
                const first = { inputTokens: 200, outputTokens: 40, cachedInputTokens: 120, totalTokens: 240 };
                const second = { inputTokens: 100, outputTokens: 60, cachedInputTokens: 50, totalTokens: 160 };
                notify("thread/tokenUsage/updated", { tokenUsage: {
                    total: { inputTokens: previousTurns * 300 + 200, outputTokens: previousTurns * 100 + 40, cachedInputTokens: previousTurns * 170 + 120 },
                    last: first, modelContextWindow: 250_000,
                } });
                notify("thread/tokenUsage/updated", { tokenUsage: {
                    total: { inputTokens: turnNumber * 300, outputTokens: turnNumber * 100, cachedInputTokens: turnNumber * 170 },
                    last: second, modelContextWindow: 250_000,
                } });
                notify("turn/completed", { turn: { ...active.turn, status: "completed", durationMs: 2470 } });
                break;
            }
            if (params.input[0].text.startsWith("phase4 handoff")) {
                mark("handoff=" + JSON.stringify(params.input[0].text));
                notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
                break;
            }
            if (captureMentionPrompt(params.input[0].text)) {
                notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
                break;
            }
            if (process.env.BEUTL_MOCK_CODEX_REFUSES_SUMMARY === "1" && params.summary !== "none") {
                const error = { message: "Unsupported parameter: 'reasoning.summary' is not supported with this model." };
                notify("turn/completed", { turn: { ...active.turn, status: "failed", error } });
                break;
            }
            if (params.input[0].text === "think aloud") {
                const think = (id, summary, isStreamed) => {
                    notify("item/started", { item: { type: "reasoning", id, summary: [], content: [] } });
                    if (isStreamed) summary.forEach((text, summaryIndex) => {
                        notify("item/reasoning/summaryPartAdded", { itemId: id, summaryIndex });
                        for (const delta of [text.slice(0, 7), text.slice(7)]) notify("item/reasoning/summaryTextDelta", { itemId: id, summaryIndex, delta });
                    });
                    notify("item/completed", { item: { type: "reasoning", id, summary, content: [] } });
                };
                think("rs_1", ["**Looking at the scene**", "**Choosing fonts**"], true);
                think("rs_2", ["**Planning the edit**"], true);
                think("rs_3", [], false);
                think("rs_4", ["**Checking a frame**", "**Writing the reply**"], false);
                notify("item/completed", { item: { type: "agentMessage", id: "message-item", text: "Done" } });
                notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
                break;
            }
            if (params.input[0].text === "wait") {
                notify("item/agentMessage/delta", { itemId: "waiting", delta: "waiting" });
                break;
            }
            if (params.input[0].text === "$editing-notes inspect the scene") {
                if (process.env.BEUTL_MOCK_UNSUPPORTED_SKILLS === "1") assert.equal(params.input.length, 1);
                else assert.deepEqual(params.input[1], { type: "skill", name: "editing-notes", path: resolve("mock-skill/SKILL.md") });
                const started = { type: "collabAgentToolCall", id: "collab-spawn", tool: "spawnAgent", senderThreadId: sessionId,
                    receiverThreadIds: ["child-thread"], status: "inProgress", prompt: "Review the video", agentType: "reviewer",
                    agentsStates: { "child-thread": { status: "running" } } };
                notify("item/started", { item: started });
                notify("item/completed", { item: { ...started, status: "completed" } });
                const child = { threadId: "child-thread", turnId: "child-turn" };
                notify("item/reasoning/summaryTextDelta", { ...child, itemId: "worker-thinking", delta: "Checking the opening frame" });
                notify("item/started", { ...child, item: { type: "commandExecution", id: "child-command", command: "render-preview",
                    status: "inProgress", isBackground: true } });
                notify("item/commandExecution/outputDelta", { ...child, itemId: "child-command", delta: "Rendering" });
                notify("item/completed", { ...child, item: { type: "commandExecution", id: "child-command", command: "render-preview",
                    status: "completed", aggregatedOutput: "Rendered", isBackground: true } });
                notify("item/agentMessage/delta", { ...child, itemId: "shared", delta: "Subagent output" });
                notify("item/completed", { ...child, item: { id: "shared", type: "agentMessage", text: "Subagent output" } });
                notify("item/completed", { item: { ...started, id: "collab-wait", tool: "wait", status: "completed",
                    agentsStates: { "child-thread": { status: "completed", message: "Review finished" } } } });
                notify("item/completed", { item: { id: "shared", type: "agentMessage", text: "Main output" } });
                notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
                break;
            }
            notify("item/agentMessage/delta", { itemId: "message-item", delta: "hello from Codex" });
            notify("item/started", { item: { type: "commandExecution", id: "command-item", command: "sample", status: "inProgress" } });
            message("item/commandExecution/requestApproval", {
                threadId: sessionId, turnId: active.turn.id, itemId: "command-item", command: "sample",
                availableDecisions: ["accept", "acceptForSession", "decline", "cancel"],
            }, "codex-permission");
            break;
        }
        case "turn/steer":
            assert.equal(params.threadId, sessionId);
            assert.equal(params.expectedTurnId, active.turn.id);
            assert.deepEqual(params.input, [{ type: "text", text: "Focus on the opening", text_elements: [] }]);
            mark(method);
            reply(id, { turnId: active.turn.id });
            notify("item/agentMessage/delta", { itemId: "steered", delta: "Following the revised prompt" });
            notify("turn/completed", { turn: { ...active.turn, status: "completed" } });
            break;
        case "turn/interrupt":
            assert.equal(params.threadId, sessionId);
            assert.equal(params.turnId, active.turn.id);
            mark(method);
            reply(id, {});
            notify("turn/completed", { turn: { ...active.turn, status: "interrupted" } });
            break;
        default:
            throw new Error("Unexpected Codex frame " + JSON.stringify(frame));
    }
}

const claudeSession = args.includes("--fork-session") ? "5d0c7a1e-90b4-4f0e-8a53-1c2f6f1f7b11"
    : args.find(arg => arg.startsWith("--resume="))?.split("=")[1] ?? "be530115-3fe5-4006-a233-8631ece46abc";
const claudeMessage = (type, value) => send({ type, uuid: randomUUID(), session_id: claudeSession, ...value });
const claudeCommands = [
    { name: "compact", description: "Summarize the conversation", argumentHint: "<focus>", builtin: true },
    { name: "shot-review", description: "Review the timeline shots", argumentHint: "<scene>" },
];
const claudeQuestions = [
    { question: "Which sections should be included?", header: "Sections", multiSelect: true,
        options: [{ label: "Intro", description: "Open with a title" }, { label: "Credits", description: "Show the credits" }] },
    { question: "What should the title be?", header: "Title", multiSelect: false,
        options: [{ label: "Untitled", description: "Use a working title" }] },
];
let claudePreToolHook;
let awaitingClaudeSteer;
let backgroundPrompt;
let interruptedPrompt;
const claudeTasks = new Map();
const claudeTasksChanged = () => claudeMessage("system", { subtype: "background_tasks_changed", tasks: [...claudeTasks.values()] });

// Starts a task that goes on after the turn, and tells about it as the CLI does.
function claudeBackgroundTask(id, call, taskType, description) {
    claudeMessage("assistant", { parent_tool_use_id: null, message: { id: "message-" + id, role: "assistant", content: [{ type: "tool_use", id: call,
        name: taskType === "local_agent" ? "Agent" : "Bash", input: { description, command: description, run_in_background: true } }] } });
    claudeTasks.set(id, { task_id: id, task_type: taskType, description });
    claudeTasksChanged();
    claudeMessage("system", { subtype: "task_started", task_id: id, tool_use_id: call, task_type: taskType, is_backgrounded: true, description });
    claudeMessage("user", { parent_tool_use_id: null, message: { role: "user", content: [{ type: "tool_result", tool_use_id: call, content: "Running" }] } });
}

function claudeTaskEnds(id, status, summary) {
    claudeMessage("system", { subtype: "task_notification", task_id: id, status, summary });
    claudeTasks.delete(id);
    claudeTasksChanged();
}

const claudeSays = (id, text) => claudeMessage("assistant", { parent_tool_use_id: null, message: { id, role: "assistant", content: [{ type: "text", text }] } });
const claudeResult = value => claudeMessage("result", { subtype: "success", is_error: false, result: "done", num_turns: 1, ...value });

// Changes the CLI's list of what is to do. What a subagent's call has done comes without an output.
let claudeTodoCalls = 0;
function claudeTodo(name, input, output, subagent = null) {
    const id = `todo-${claudeTodoCalls++}`;
    claudeMessage("assistant", { parent_tool_use_id: subagent, message: { id: "message-" + id, role: "assistant", content: [{ type: "tool_use", name, id, input }] } });
    claudeMessage("user", { parent_tool_use_id: subagent, ...(!subagent && { tool_use_result: output }), message: { role: "user", content: [
        { type: "tool_result", tool_use_id: id, content: "Done" }] } });
}

const claudePlans = {
    "plan the teaser"() {
        claudeTodo("TaskCreate", { subject: "Cut the clips", description: "" }, { task: { id: "1", subject: "Cut the clips" } });
        claudeTodo("TaskCreate", { subject: "Add the title", description: "" }, { task: { id: "2", subject: "Add the title" } });
        claudeTodo("TaskUpdate", { taskId: "1", status: "in_progress" }, { success: true, taskId: "1", updatedFields: ["status"] });
        claudeTodo("TaskUpdate", { taskId: "9", status: "completed" }, { success: false, taskId: "9", updatedFields: [], error: "Task not found" });
        claudeTodo("TodoWrite", { todos: [{ content: "Watch the clips", status: "pending" }] }, undefined, "editor-call");
        claudeTodo("TaskCreate", { subject: "Watch the clips", description: "" }, undefined, "editor-call");
        claudeTodo("TaskUpdate", { task_id: "3", subject: "Watch every clip" }, undefined, "editor-call");
        claudeTodo("TaskUpdate", { task_id: "1", status: "completed" }, undefined, "editor-call");
        claudeTodo("TaskUpdate", { taskId: "2", subject: "Add the title and the date" }, { success: true, taskId: "2", updatedFields: ["subject"] });
    },
    "go on with the teaser"() {
        claudeTodo("TaskGet", { taskId: "2" }, { task: { id: "2", subject: "Add the title and the date", description: "", status: "pending" } });
        claudeTodo("TaskUpdate", { taskId: "2", status: "completed" }, { success: true, taskId: "2", updatedFields: ["status"] });
    },
    // Takes up what was done.
    "change the title of the teaser"() {
        claudeTodo("TaskUpdate", { taskId: "2", status: "in_progress" }, { success: true, taskId: "2", updatedFields: ["status"] });
        claudeTodo("TaskUpdate", { taskId: "2", status: "completed" }, { success: true, taskId: "2", updatedFields: ["status"] });
    },
    "plan the trailer"() {
        claudeTodo("TaskCreate", { subject: "Pick the music", description: "" }, { task: { id: "4", subject: "Pick the music" } });
        claudeTodo("TaskList", {}, { tasks: [
            { id: "1", subject: "Cut the clips", status: "completed" }, { id: "2", subject: "Add the title and the date", status: "completed" },
            { id: "3", subject: "Watch the clips", status: "in_progress" }, { id: "4", subject: "Pick the music", status: "pending" }] });
        claudeTodo("TaskUpdate", { taskId: "3", status: "deleted" }, { success: true, taskId: "3", updatedFields: ["deleted"] });
        claudeTodo("TaskUpdate", { taskId: "4", status: "deleted" }, { success: true, taskId: "4", updatedFields: ["deleted"] });
    },
    // What it has instead with CLAUDE_CODE_ENABLE_TASKS=0.
    "plan the credits"() {
        claudeTodo("TodoWrite", { todos: [{ content: "List the names", status: "completed" }, { content: "Let them roll", status: "in_progress" }] });
    },
};

// The CLI starts a turn by itself when a task has ended, and edits the scene in it. A message waits until that turn is over.
let claudeBusy = false;
const claudeQueued = [];
function claudeGoesOn() {
    claudeBusy = true;
    claudeMessage("system", { subtype: "init", model: "claude-opus-test", slash_commands: [], skills: [] });
    claudeMessage("system", { subtype: "status", status: "requesting" });
    // The model takes seconds to say something.
    if (existsSync("claude-thinks")) whenFileExists("claude-thought", claudeEdits);
    else claudeEdits();
}

function claudeEdits() {
    claudeMessage("assistant", { parent_tool_use_id: null, message: { id: "message-went-on", role: "assistant", content: [
        { type: "tool_use", name: "mcp__beutl__edit", id: "went-on-edit", input: { name: "Clip" } }] } });
    claudeMessage("control_request", { request_id: "mock-went-on-hook", request: {
        subtype: "hook_callback", callback_id: claudePreToolHook, tool_use_id: "went-on-edit", input: {
            hook_event_name: "PreToolUse", tool_name: "mcp__beutl__edit", tool_input: { name: "Clip" }, tool_use_id: "went-on-edit",
            cwd: process.cwd(), session_id: claudeSession, transcript_path: "mock-transcript.jsonl",
        },
    } });
}

function whenFileExists(name, action) {
    const timer = setInterval(() => {
        if (!existsSync(name)) return;
        clearInterval(timer);
        action();
    }, 20);
}

// The CLI tells nobody what it calls the session, but writes it into the transcript.
function writeClaudeTitle(aiTitle) {
    const cwd = realpathSync.native(process.cwd());
    const folder = join(process.env.CLAUDE_CONFIG_DIR, "projects", cwd.replace(/[^a-zA-Z0-9]/g, "-"));
    mkdirSync(folder, { recursive: true });
    const lines = [{ type: "user", cwd, message: { role: "user", content: "name the session" } }, { type: "ai-title", aiTitle }];
    writeFileSync(join(folder, claudeSession + ".jsonl"), lines.map(line => JSON.stringify({ ...line, sessionId: claudeSession }) + "\n").join(""));
}

let claudeReads;
function claudeReadsNext() {
    const [file] = claudeReads.files;
    if (!file) claudeThinkingReply(claudeReads.prompt);
    else claudeMessage("control_request", { request_id: "mock-read", request: {
        subtype: "can_use_tool", tool_name: "Read", input: { file_path: file }, tool_use_id: "read" } });
}

function claude(frame) {
    if (frame.type === "control_request") {
        const { request_id, request } = frame;
        const respond = response => claudeMessage("control_response", { response: { subtype: "success", request_id, response } });
        if (["set_model", "set_permission_mode", "apply_flag_settings"].includes(request.subtype)) {
            if (request.mode === "bypassPermissions" && !args.includes("--allow-dangerously-skip-permissions")) {
                claudeMessage("control_response", { response: { subtype: "error", request_id, error: "Cannot bypass permissions." } });
                return;
            }
            mark(`claude ${request.subtype} ${request.model ?? request.mode ?? JSON.stringify(request.settings)}`);
            respond({ mode: request.mode });
            return;
        }
        if (request.subtype === "interrupt") {
            mark("claude interrupt");
            respond({ still_queued: [] });
            if (contextMax === null) return;
            claudeMessage("result", { subtype: "error_during_execution", is_error: true, errors: ["interrupted"], user_message_uuids: [interruptedPrompt] });
            return;
        }
        if (request.subtype === "stop_task" && claudeTasks.has(request.task_id)) {
            claudeTaskEnds(request.task_id, "stopped", "Stopped");
            respond({});
            return;
        }
        if (request.subtype === "stop_task") {
            assert.equal(request.task_id, "actual-task-id");
            mark("claude stop_task " + request.task_id);
            claudeMessage("control_response", { response: { subtype: "success", request_id, response: {} } });
            claudeMessage("system", { subtype: "task_notification", task_id: request.task_id, status: "stopped", summary: "Cancelled" });
            claudeThinkingReply(backgroundPrompt);
            return;
        }
        if (request.subtype === "get_usage") {
            assert.equal(request.skip_behaviors, true);
            if (planUsed) mark("claude get_usage");
            const window = (utilization, days) => ({ utilization, resets_at: new Date((planReset + days * 86_400) * 1000).toISOString() });
            respond({ subscription_type: planUsed ? "max" : null, rate_limits_available: !!planUsed, behaviors: null, rate_limits: planUsed ? {
                five_hour: window(planUsed, 0), seven_day: window(31, 1), seven_day_opus: null, seven_day_sonnet: null,
                model_scoped: [{ display_name: "Fable", ...window(4, 1) }], extra_usage: { is_enabled: paysForMore },
            } : null });
            return;
        }
        if (request.subtype === "get_context_usage") {
            assert.equal(request.detail, "summary");
            mark("claude get_context_usage");
            if (contextMax === null) {
                writeFileSync("context-pending", "");
                return;
            }
            claudeMessage("control_response", { response: { subtype: "success", request_id, response: {
                totalTokens: 20_000, maxTokens: contextMax, rawMaxTokens: 1_000_000, autoCompactThreshold: 390_000,
                apiUsage: { input_tokens: 15_000, output_tokens: 2_000, cache_read_input_tokens: 3_000, cache_creation_input_tokens: 0 },
            } } });
            return;
        }
        assert.equal(request.subtype, "initialize");
        if (answer || discovering) assert.ok(!request.askWhenAutoModeCannotCheck);
        else if (request.askWhenAutoModeCannotCheck) mark("claude ask unchecked");
        if (answer) {
            assert.equal(process.env.CLAUDE_CODE_DISABLE_CLAUDE_MDS, "1");
            mark("asked in " + JSON.stringify({ args: args.filter(arg => /^--(model|effort|tools|max-turns|setting-sources|no-session|resume)/.test(arg)),
                instructions: request.systemPrompt, title: request.title, settings: request.settings, hooks: request.hooks }));
            respond({ commands: [], output_style: "default", available_output_styles: [], account: {}, models: [], settings_applied: true });
            return;
        }
        if (!discovering) {
            assert.ok(args.includes("--include-partial-messages"));
            assert.equal(request.mcpServers.beutl.command, "tool-host");
        }
        assert.ok(args.includes("--strict-mcp-config"));
        assert.match(args.join(" "), /--setting-sources[ =]user,project/);
        assert.ok(process.env.CLAUDE_CONFIG_DIR);
        assert.ok(process.env.CLAUDE_CODE_ENABLE_TODO_TOOLS);
        claudePreToolHook = request.hooks?.PreToolUse?.[0]?.hookCallbackIds?.[0];
        const resume = args.find(arg => arg.startsWith("--resume="));
        const forkedAt = args.find(arg => arg.startsWith("--resume-session-at="))?.split("=")[1];
        assert.equal(forkedAt !== undefined, args.includes("--fork-session"));
        mark(forkedAt ? `fork ${resume.split("=")[1]} ${forkedAt}` : resume ? "claude " + resume.slice(2) : "claude initialize");
        if (request.promptSuggestions) mark("claude suggests prompts");
        const effort = args.find(arg => arg.startsWith("--effort="));
        if (effort) mark("claude " + effort.slice(2));
        claudeMessage("control_response", {
            response: {
                subtype: "success", request_id,
                response: {
                    commands: claudeCommands, output_style: "default", available_output_styles: [], account: {}, mcp_servers_applied: true, hook_on_failure_supported: true,
                    models: [{ value: "opus", resolvedModel: "claude-opus-test", displayName: "Opus Test",
                        description: "Test model", supportedEffortLevels: ["low", "high"], supportsEffort: true }],
                },
            },
        });
        return;
    }
    const block = { type: "tool_use", name: "mcp__beutl__edit", id: "toolu_claude", input: { name: "Clip" } };
    if (frame.type === "user" && claudeBusy) {
        claudeQueued.push(frame);
        return;
    }
    if (frame.type === "user" && answer) {
        mark("asked=" + JSON.stringify(frame.message.content));
        claudeMessage("result", { subtype: "success", is_error: false, result: answer, num_turns: 1 });
        return;
    }
    if (frame.type === "user") {
        mark("claude prompt");
        assert.equal(discovering, false);
        const content = frame.message.content;
        if (args.includes("--resume-session-at=lost-entry")) {
            claudeMessage("result", { subtype: "error_during_execution", is_error: true,
                errors: ["No message found with message.uuid of: lost-entry"], user_message_uuids: [frame.uuid] });
            return;
        }
        if (typeof content === "string" && content.startsWith("phase4 handoff")) {
            mark("handoff=" + JSON.stringify(content));
            claudeThinkingReply(frame.uuid);
            return;
        }
        if (awaitingClaudeSteer) {
            assert.equal(content, "Keep only the title");
            assert.equal(frame.priority, "now");
            assert.deepEqual(frame.origin, { kind: "human" });
            assert.notEqual(frame.uuid, awaitingClaudeSteer);
            // The steered input may start as the original response finishes.
            claudeMessage("result", { subtype: "success", is_error: false, result: "original result", user_message_uuid: awaitingClaudeSteer });
            mark("claude steer");
            claudeThinkingReply(frame.uuid);
            awaitingClaudeSteer = undefined;
            return;
        }
        if (typeof content === "string" && content.startsWith("open ")) {
            claudeReads = { files: content.split("\n")[0].slice(5).split(" "), prompt: frame.uuid };
            claudeReadsNext();
            return;
        }
        if (content === "name the session") writeClaudeTitle("Kissa Mori opener");
        contextMax = 200_000;
        unchecked = content === "unchecked";
        denyClaudeTool = content === "reject" || (Array.isArray(content) && content.some(item => item.text === "reject"));
        claudeMessage("system", { subtype: "init", slash_commands: ["compact", "help"], skills: ["shot-review", "look-chain"] });
        if (content === "suggest a prompt") {
            claudeResult({ user_message_uuids: [frame.uuid] });
            claudeMessage("prompt_suggestion", { suggestion: "Now add the credits" });
            return;
        }
        if (content === "name the session") {
            claudeSays("message-named", "Done");
            claudeResult({ user_message_uuids: [frame.uuid] });
            return;
        }
        if (content === "limit reached") {
            planUsed = 100;
            const text = "You've hit your 5-hour limit · resets 6:26am (Asia/Tokyo)";
            claudeMessage("rate_limit_event", { rate_limit_info: { status: "rejected", rateLimitType: "five_hour", resetsAt: planReset } });
            claudeMessage("assistant", { parent_tool_use_id: null, error: "rate_limit", message: { id: "message-limit", role: "assistant",
                model: "<synthetic>", content: [{ type: "text", text }] } });
            claudeMessage("result", { subtype: "success", is_error: true, api_error_status: 429, result: text, user_message_uuids: [frame.uuid] });
            return;
        }
        if (Object.hasOwn(claudePlans, content)) {
            claudePlans[content]();
            claudeMessage("control_request", { request_id: "mock-todo-hook", request: {
                subtype: "hook_callback", callback_id: claudePreToolHook, tool_use_id: "next-todo", input: {
                    hook_event_name: "PreToolUse", tool_name: "TaskUpdate", tool_input: {}, tool_use_id: "next-todo",
                    cwd: process.cwd(), session_id: claudeSession, transcript_path: "mock-transcript.jsonl",
                },
            } });
            return;
        }
        if (content === "leave a command running") {
            claudeBackgroundTask("render", "render-call", "local_bash", "render-preview");
            claudeSays("message-left", "I will report when the render is done.");
            claudeResult({ user_message_uuids: [frame.uuid], usage: { input_tokens: 10, output_tokens: 5 },
                modelUsage: { "claude-opus-test": { inputTokens: 1000, outputTokens: 500 } } });
            whenFileExists("render-done", () => {
                claudeTaskEnds("render", "completed", "Rendered 12 frames");
                claudeGoesOn();
            });
            return;
        }
        if (content === "leave an agent working") {
            claudeBackgroundTask("reviewer", "reviewer-call", "local_agent", "Review the shots");
            claudeSays("message-left", "The reviewer is at work.");
            claudeResult({ user_message_uuids: [frame.uuid], usage: { input_tokens: 10, output_tokens: 5 } });
            // The CLI does not go on after an agent that was stopped.
            whenFileExists("review-stopped", () => claudeTaskEnds("reviewer", "stopped", "Stopped"));
            whenFileExists("review-done", () => {
                claudeMessage("assistant", { parent_tool_use_id: "reviewer-call", message: { id: "message-reviewer", role: "assistant",
                    content: [{ type: "text", text: "The second shot is too long" }] } });
                claudeTaskEnds("reviewer", "completed", "One shot is too long");
                claudeMessage("system", { subtype: "init", model: "claude-opus-test", slash_commands: [], skills: [] });
                claudeSays("message-reviewed", "The review is done.");
                claudeResult({ origin: { kind: "task-notification" }, usage: { input_tokens: 20, output_tokens: 7 } });
            });
            return;
        }
        if (content === "answer after a while") {
            setTimeout(() => claudeThinkingReply(frame.uuid), 2200);
            return;
        }
        if (content === "work until interrupted") {
            interruptedPrompt = frame.uuid;
            claudeSays("message-working", "Working");
            return;
        }
        if (content === "say hello") {
            claudeSays("message-hello", "Hello");
            // A turn that the CLI began by itself says nothing about the message.
            claudeResult({ origin: { kind: "task-notification" } });
            claudeSays("message-hello-again", "Hello again");
            claudeResult({ user_message_uuids: [frame.uuid] });
            return;
        }
        if (typeof content === "string" && content.startsWith("phase4 usage")) {
            const model = content.endsWith("switch") ? "claude-sonnet-test" : "claude-opus-test";
            const window = content.endsWith("fallback") ? 200_000 : content === "phase4 usage" ? 150_000 : 1_000_000;
            contextMax = content.endsWith("timeout") ? null : content.endsWith("limited") ? 400_000 : window;
            claudeMessage("assistant", {
                parent_tool_use_id: null,
                message: { id: frame.uuid, model, role: "assistant", content: [{ type: "text", text: "Ready" }],
                    usage: { input_tokens: 90_000, output_tokens: 5_000, cache_read_input_tokens: 20_000, cache_creation_input_tokens: 3_000 } },
            });
            claudeMessage("result", { subtype: "success", is_error: false, result: "Ready", user_message_uuid: frame.uuid, num_turns: 2,
                usage: { input_tokens: 210_000, output_tokens: 6_000, cache_read_input_tokens: 24_000, cache_creation_input_tokens: 3_000 },
                modelUsage: { [model]: content.endsWith("fallback") ? {} : { contextWindow: window } },
            });
            return;
        }
        if (content === "/compact") {
            contextMax = 150_000;
            mark("claude /compact");
            claudeMessage("system", { subtype: "status", status: "compacting" });
            claudeMessage("system", { subtype: "compact_boundary", compact_metadata: { trigger: "manual", pre_tokens: 118_000 } });
            claudeMessage("result", { subtype: "success", is_error: false, result: "Compacted", user_message_uuid: frame.uuid,
                modelUsage: { "claude-opus-test": { contextWindow: 150_000 } },
            });
            return;
        }
        if (content === "phase3 metrics") {
            claudeMessage("system", { subtype: "status", status: "compacting" });
            claudeMessage("system", { subtype: "compact_boundary", compact_metadata: { trigger: "auto", pre_tokens: 1000 } });
            claudeMessage("system", { subtype: "api_retry", attempt: 1, max_retries: 2, retry_delay_ms: 50, error_status: 503, error: "server_error" });
            claudeMessage("result", { subtype: "success", is_error: false, result: "Ready", user_message_uuid: frame.uuid,
                duration_ms: 3420, usage: { input_tokens: 200, output_tokens: 140, cache_read_input_tokens: 800, cache_creation_input_tokens: 60 },
                modelUsage: { "claude-opus-test": {} },
            });
            return;
        }
        if (content === "stop background task") {
            backgroundPrompt = frame.uuid;
            claudeMessage("system", { subtype: "task_started", task_id: "actual-task-id", tool_use_id: "visible-tool-id",
                task_type: "local_bash", is_backgrounded: true, description: "Render reference frames" });
            return;
        }
        if (content === "unknown task status") {
            claudeMessage("system", { subtype: "task_started", task_id: "future-task", tool_use_id: "future-tool",
                task_type: "local_bash", is_backgrounded: true, description: "Render previews" });
            // A newer CLI can report a task status that the app does not know.
            claudeMessage("system", { subtype: "task_notification", task_id: "future-task", status: "killed", summary: "Stopped" });
            claudeThinkingReply(frame.uuid);
            return;
        }
        if (captureMentionPrompt(content)) {
            claudeThinkingReply(frame.uuid);
            return;
        }
        if (content === "wait to steer") {
            awaitingClaudeSteer = frame.uuid;
            claudeMessage("stream_event", {
                event: { type: "content_block_delta", index: 0, delta: { type: "thinking_delta", thinking: "Waiting for a steer" } },
                parent_tool_use_id: null,
            });
            return;
        }
        if (content === "rich interaction" || (Array.isArray(content) && content.some(item => item.text === "rich interaction"))) {
            claudeRichInteraction();
            return;
        }
        if (content === "thinking before text" || (Array.isArray(content) && content.some(item => item.text === "thinking before text"))) {
            claudeThinkingReply(frame.uuid);
            return;
        }
        claudeMessage("stream_event", { event: { type: "message_start", message: { id: "message-claude" } }, parent_tool_use_id: null });
        claudeMessage("stream_event", {
            event: { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: "hello from Claude" } },
            parent_tool_use_id: null,
        });
        claudeMessage("stream_event", {
            event: { type: "content_block_delta", index: 2, delta: { type: "text_delta", text: "more from Claude" } },
            parent_tool_use_id: null,
        });
        claudeMessage("assistant", {
            message: { id: "message-claude", role: "assistant", content: [
                { type: "text", text: "hello from Claude" }, block, { type: "text", text: "more from Claude" },
            ] },
            parent_tool_use_id: null,
        });
        claudeMessage("control_request", {
            request_id: "mock-permission",
            request: { subtype: "can_use_tool", tool_name: block.name, input: block.input, tool_use_id: block.id,
                auto_mode_unchecked: unchecked, permission_suggestions: [{ type: "addRules", rules: [{ toolName: block.name }], behavior: "allow", destination: "session" }] },
        });
    } else if (frame.type === "control_response") {
        if (frame.response.request_id === "mock-read") {
            mark(`read ${claudeReads.files.shift()}=${frame.response.response.behavior}`);
            claudeReadsNext();
            return;
        }
        if (frame.response.request_id === "mock-went-on-hook") {
            mark("claude went on, hook=" + (frame.response.response.hookSpecificOutput?.permissionDecision ?? "none"));
            claudeMessage("control_request", { request_id: "mock-went-on", request: {
                subtype: "can_use_tool", tool_name: "mcp__beutl__edit", input: { name: "Clip" }, tool_use_id: "went-on-edit" } });
            return;
        }
        if (frame.response.request_id === "mock-went-on") {
            claudeMessage("user", { parent_tool_use_id: null, message: { role: "user", content: [
                { type: "tool_result", tool_use_id: "went-on-edit", content: "Placed the render" }] } });
            claudeSays("message-went-on", "The render is in the scene.");
            claudeResult({ origin: { kind: "task-notification" }, usage: { input_tokens: 30, output_tokens: 9 },
                modelUsage: { "claude-opus-test": { inputTokens: 2000, outputTokens: 900 } } });
            claudeBusy = false;
            for (const queued of claudeQueued.splice(0)) claude(queued);
            return;
        }
        if (frame.response.request_id === "mock-todo-hook") {
            mark("claude todo, hook=" + (frame.response.response.hookSpecificOutput?.permissionDecision ?? "none"));
            claudeResult();
            return;
        }
        if (frame.response.request_id === "mock-question-hook") {
            assert.equal(frame.response.response.hookSpecificOutput.permissionDecision, "ask");
            claudeMessage("control_request", { request_id: "mock-question", request: {
                subtype: "can_use_tool", tool_name: "AskUserQuestion", input: { questions: claudeQuestions }, tool_use_id: "ask",
            } });
            return;
        }
        if (frame.response.request_id === "mock-question") {
            const response = frame.response.response;
            assert.equal(response.behavior, "allow");
            assert.deepEqual(response.updatedInput, { questions: claudeQuestions,
                answers: { [claudeQuestions[0].question]: "Intro, Credits, Interview", [claudeQuestions[1].question]: "City at night" } });
            claudeMessage("result", { subtype: "success", is_error: false, result: "done" });
            return;
        }
        assert.equal(frame.response.request_id, "mock-permission");
        if (unchecked) mark("updated=" + JSON.stringify(frame.response.response.updatedPermissions));
        assert.equal(frame.response.response.behavior, denyClaudeTool ? "deny" : "allow");
        claudeMessage("user", {
            message: {
                role: "user", content: [{
                    type: "tool_result", tool_use_id: block.id, is_error: denyClaudeTool,
                    content: [{ type: "text", text: denyClaudeTool ? "denied" : "created" }],
                }],
            },
            parent_tool_use_id: null,
        });
        claudeMessage("result", { subtype: "success", is_error: false, result: "done" });
    } else {
        throw new Error("Unexpected Claude frame " + JSON.stringify(frame));
    }
}

function claudeThinkingReply(inputId) {
    claudeMessage("stream_event", { event: { type: "message_start", message: { id: "message-thinking" } }, parent_tool_use_id: null });
    claudeMessage("stream_event", {
        event: { type: "content_block_delta", index: 0, delta: { type: "thinking_delta", thinking: "Plan the reply" } },
        parent_tool_use_id: null,
    });
    claudeMessage("assistant", {
        message: { id: "message-thinking", role: "assistant", content: [{ type: "thinking", thinking: "Plan the reply" }] },
        parent_tool_use_id: null,
    });
    claudeMessage("stream_event", {
        event: { type: "content_block_delta", index: 1, delta: { type: "text_delta", text: "Single reply after thinking" } },
        parent_tool_use_id: null,
    });
    claudeMessage("assistant", {
        message: { id: "message-thinking", role: "assistant", content: [{ type: "text", text: "Single reply after thinking" }] },
        parent_tool_use_id: null,
    });
    claudeMessage("result", { subtype: "success", is_error: false, result: "done", user_message_uuid: inputId });
}

function claudeRichInteraction() {
    const assistant = (id, content, parent_tool_use_id = null) => claudeMessage("assistant", {
        message: { id, role: "assistant", content }, parent_tool_use_id,
    });
    assistant("claude-root", [
        { type: "tool_use", name: "Agent", id: "claude-agent", input: { description: "Review shots", subagent_type: "scene-reviewer" } },
        { type: "tool_use", name: "Bash", id: "claude-bash", input: { command: "render-preview", run_in_background: true } },
    ]);
    const scoped = { parent_tool_use_id: "claude-agent" };
    claudeMessage("stream_event", { ...scoped, event: { type: "message_start", message: { id: "claude-child" } } });
    claudeMessage("stream_event", { ...scoped, event: { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: "Checking shots" } } });
    claudeMessage("stream_event", { ...scoped, event: { type: "content_block_delta", index: 1, delta: { type: "thinking_delta", thinking: "Inspect scene" } } });
    assistant("claude-child", [
        { type: "text", text: "Checking shots" },
        { type: "tool_use", name: "Read", id: "claude-read", input: { file_path: "scene.beutl" } },
    ], "claude-agent");
    claudeMessage("tool_progress", { ...scoped, tool_use_id: "claude-read", tool_name: "Read", elapsed_time_seconds: 1 });
    claudeMessage("user", { ...scoped, message: {
        role: "user", content: [{ type: "tool_result", tool_use_id: "claude-read", content: "Read the scene" }],
    } });
    claudeMessage("system", { subtype: "task_started", task_id: "render-task", tool_use_id: "claude-bash", task_type: "local_bash",
        is_backgrounded: true, description: "Render previews" });
    claudeMessage("system", { subtype: "task_progress", task_id: "render-task", description: "Render previews", summary: "Rendering frames" });
    claudeMessage("system", { subtype: "task_notification", task_id: "render-task", status: "completed", summary: "Rendered 12 frames" });
    assert.ok(claudePreToolHook);
    claudeMessage("control_request", { request_id: "mock-question-hook", request: {
        subtype: "hook_callback", callback_id: claudePreToolHook, tool_use_id: "ask", input: {
            hook_event_name: "PreToolUse", tool_name: "AskUserQuestion", tool_input: { questions: claudeQuestions },
            tool_use_id: "ask", cwd: process.cwd(), session_id: claudeSession, transcript_path: "mock-transcript.jsonl",
        },
    } });
}

lines.on("line", line => {
    const frame = JSON.parse(line);
    if (provider === "acp") acp(frame);
    else if (provider === "codex") codex(frame);
    else if (provider === "claude") claude(frame);
    else throw new Error("Unknown mock agent " + provider);
});
