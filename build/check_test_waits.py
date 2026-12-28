#!/usr/bin/env python3
"""Finds waits in the tests that fail now and then on a busy machine.

A CI runner runs four test hosts on four cores, and a host has been seen to stand still for seconds. Reports:

- an async assertion of NUnit that nothing awaits: it returns a task, so the test goes on, and ends, without it;
- a wait for something that has to happen with a limit below 30 seconds, given in the wait or as a number of attempts;
- an assertion that something took less than 10 seconds.

Use TestLimits.Hang and TestLimits.UntilAsync (tests/TestLimits.cs) instead. A wait that is short on purpose, such as one
for something that must not happen, says why in a comment on its line or the line before: "// short wait: <reason>".
tests/README.md tells more.
"""

from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SHORTEST_LIMIT = 30.0
SHORTEST_ELAPSED = 10.0

ASYNC_ASSERTION = re.compile(r"(?<![\w.])Assert\.(ThrowsAsync|CatchAsync|ThatAsync|MultipleAsync|DoesNotThrowAsync)\b")
# A statement can follow these without a bracket or a semicolon. Five characters hold either and the one before it.
ENDS_IN_KEYWORD = re.compile(r"\b(?:else|do)$")
WAIT = re.compile(
    r"\b(\w*(?:WaitAsync|WaitUntil|WaitUntilAsync|UntilAsync|SpinUntil|PumpUntil|SignalAndWait|WaitAll|WaitOne|WaitForExit)"
    r"|(?<=\.)(?:Wait|Join))\s*\(")
# These also take their limit as a number of milliseconds, last. A limit of zero only looks.
TAKES_MILLISECONDS = re.compile(r"^(?:Wait|Join|WaitOne|WaitAll|WaitForExit|SpinUntil|SignalAndWait)$")
ELAPSED = re.compile(r"\b(?:Elapsed|GetElapsedTime\([^()]*\)),\s*Is\.LessThan(?:OrEqualTo)?\(")
TIME = re.compile(r"^(?:System\.)?TimeSpan\.From(Milliseconds|Seconds)\(\s*([\d_.]+)\s*\)$")
COUNTED_LOOP = re.compile(r"\bfor\s*\(\s*int\s+(\w+)\s*=\s*0\s*;([^;]*)\b\1\s*<\s*(\d[\d_]*)([^;]*);[^;)]*\)")
NAMED_LIMIT = re.compile(
    r"(?<![\w.])([a-z]\w*(?:[Tt]imeout|[Ll]imit|[Dd]eadline)|timeout|limit|deadline)\s*=\s*"
    r"(?:DateTime\.UtcNow\s*\+\s*)?(TimeSpan\.From(?:Seconds|Milliseconds)\([\d_.]+\))\s*;")
PAUSE = re.compile(r"\b(?:Task\.Delay|Thread\.Sleep)\(\s*(?:TimeSpan\.FromMilliseconds\(\s*)?(\d[\d_]*)")
EXPECTS_NOTHING = re.compile(r"\bIs\.False\b|\bIsFalse\b|\bTimeoutException\b|\bIs\.Not\.EqualTo\(")
REASON = re.compile(r"//\s*short wait:\s*\S")

# What a file has to have for any of the above, to look closely at few of them.
CANDIDATE = re.compile(
    r"TimeSpan\.From(?:Seconds|Milliseconds)\(\s*\d|(?:Task\.Delay|Thread\.Sleep)\(\s*\d|[(,]\s*\d[\d_]*\s*\)"
    r"|(?<!await )(?<!return )Assert\.(?:Throws|Catch|That|Multiple|DoesNotThrow)Async\b")

TOKEN = re.compile(
    r'//[^\n]*|/\*.*?\*/|\$*"""+(?:.*?)"""+|\$?@\$?"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|\'(?:\\.|[^\'\\\n])+\'', re.S)


def mask(source: str) -> str:
    """The source with its comments and strings blanked out, every character where it was."""
    return TOKEN.sub(lambda m: re.sub(r"[^\n]", " ", m[0]), source)


def closing(code: str, start: int) -> int:
    """The index of the bracket that closes the one at start."""
    depth = 0
    for index in range(start, len(code)):
        if code[index] in "([{":
            depth += 1
        elif code[index] in ")]}":
            depth -= 1
            if depth == 0:
                return index
    return len(code) - 1


def arguments(code: str, start: int) -> list[str]:
    """The arguments of the call whose bracket is at start."""
    end, depth, begin, found = closing(code, start), 0, start + 1, []
    for index in range(start + 1, end):
        if code[index] in "([{":
            depth += 1
        elif code[index] in ")]}":
            depth -= 1
        elif code[index] == "," and depth == 0:
            found.append(code[begin:index].strip())
            begin = index + 1
    return found + [code[begin:end].strip()]


def seconds(argument: str) -> float | None:
    match = TIME.match(argument)
    if match is None:
        return None
    return float(match[2].replace("_", "")) * (0.001 if match[1] == "Milliseconds" else 1)


def statement(code: str, index: int) -> str:
    start = max(code.rfind(character, 0, index) for character in ";{}")
    end = code.find(";", index)
    return code[start + 1:end if end >= 0 else len(code)]


def check(source: str) -> list[tuple[int, str]]:
    """The line and the problem of every wait in the source that can fail now and then."""
    if not CANDIDATE.search(source):
        return []
    code, lines, problems = mask(source), source.splitlines(), []

    def report(index: int, problem: str) -> None:
        line = code.count("\n", 0, index)
        if not any(REASON.search(text) for text in lines[max(line - 1, 0):line + 1]):
            problems.append((line + 1, problem))

    for match in ASYNC_ASSERTION.finditer(code):
        before = code[:match.start()].rstrip()
        if not before or before[-1] in ";{})" or ENDS_IN_KEYWORD.search(before[-5:]):
            report(match.start(), f"Assert.{match[1]} returns a task: await it.")

    for match in WAIT.finditer(code):
        bracket = match.end() - 1
        given = arguments(code, bracket)
        limits = [seconds(argument) for argument in given]
        if TAKES_MILLISECONDS.match(match[1]) and re.match(r"^\d[\d_]*$", given[-1]) and not code[:match.start()].endswith("string."):
            limits.append(int(given[-1].replace("_", "")) / 1000 or None)
        short = [limit for limit in limits if limit is not None and limit < SHORTEST_LIMIT]
        if short and not EXPECTS_NOTHING.search(statement(code, match.start())):
            report(match.start(), f"{match[1]} gives up after {short[0]:g} s: use TestLimits.Hang.")

    for match in NAMED_LIMIT.finditer(code):
        limit = seconds(match[2])
        if limit < SHORTEST_LIMIT:
            report(match.start(), f"{match[1]} is {limit:g} s: use TestLimits.Hang.")

    for match in ELAPSED.finditer(code):
        limit = seconds(arguments(code, match.end() - 1)[0])
        if limit is not None and limit < SHORTEST_ELAPSED:
            report(match.start(), f"Nothing has to be over within {limit:g} s on a busy machine: use TestLimits.Hang.")

    for match in COUNTED_LOOP.finditer(code):
        rest = code[match.end():]
        begin = match.end() + len(rest) - len(rest.lstrip())
        body = code[begin:closing(code, begin) + 1] if code[begin:begin + 1] == "{" else code[begin:code.find(";", begin) + 1]
        # A return in a function inside the loop does not end the loop.
        for inner in reversed(list(re.finditer(r"=>\s*\{", body))):
            body = body[:inner.start()] + body[closing(body, inner.end() - 1) + 1:]
        pauses = [int(value.replace("_", "")) for value in PAUSE.findall(body)]
        ends_early = "&&" in match[2] + match[4] or re.search(r"\bbreak;|\breturn\b", body)
        limit = int(match[3].replace("_", "")) * sum(pauses) / 1000
        if pauses and ends_early and limit < SHORTEST_LIMIT:
            report(match.start(), f"The loop gives up after {limit:g} s: use TestLimits.UntilAsync.")

    return sorted(problems)


def verify(root: Path = ROOT) -> list[str]:
    problems = []
    for path in sorted((root / "tests").rglob("*.cs")):
        parts = path.relative_to(root).parts
        if "bin" in parts or "obj" in parts or any("Benchmark" in part for part in parts):
            continue
        for line, problem in check(path.read_text(encoding="utf-8-sig")):
            problems.append(f"{'/'.join(parts)}:{line}: {problem}")
    return problems


if __name__ == "__main__":
    found = verify()
    print("\n".join(found))
    sys.exit(1 if found else 0)
