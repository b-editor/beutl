import tempfile
import unittest
from pathlib import Path

import check_test_waits as waits


def problems(body):
    return [problem for _, problem in waits.check("class T { async Task M() {\n" + body + "\n} }")]


class CheckTests(unittest.TestCase):
    def assertFine(self, body):
        self.assertEqual(problems(body), [])

    def assertReported(self, body, *words):
        found = problems(body)
        self.assertEqual(len(found), 1, found)
        for word in words:
            self.assertIn(word, found[0])

    def test_an_async_assertion_that_nothing_awaits_is_reported(self):
        self.assertReported("Assert.ThrowsAsync<IOException>(async () => await Run());", "Assert.ThrowsAsync", "await it")
        self.assertReported("if (x) Assert.CatchAsync(() => Run());", "Assert.CatchAsync")
        self.assertReported("if (x) Stop(); else Assert.ThrowsAsync<IOException>(() => Run());", "Assert.ThrowsAsync")
        self.assertReported("if (x)\n    Stop();\nelse\n    Assert.ThatAsync(() => Run(), Is.True);", "Assert.ThatAsync")
        self.assertReported("do Assert.CatchAsync(() => Run()); while (x);", "Assert.CatchAsync")
        self.assertFine("await Assert.ThrowsAsync<IOException>(async () => await Run());")
        self.assertFine("IOException? error = await Assert.ThrowsAsync<IOException>(() => Run());")
        self.assertFine("return Assert.ThatAsync(() => Run(), Is.True);")
        self.assertFine("if (x) Stop(); else await Assert.ThrowsAsync<IOException>(() => Run());")
        self.assertFine("Task todo = Assert.ThatAsync(() => Run(), Is.True);")
        self.assertFine("Assert.Throws<IOException>(() => Run());")

    def test_a_short_limit_for_something_that_has_to_happen_is_reported(self):
        self.assertReported("await task.WaitAsync(TimeSpan.FromSeconds(5));", "WaitAsync", "5 s", "TestLimits.Hang")
        self.assertReported("Assert.That(gate.Wait(TimeSpan.FromMilliseconds(500)), Is.True);", "Wait", "0.5 s")
        self.assertReported(
            "await HeadlessTestHelpers.WaitUntilAsync(\n    () => { Render(); return done; },\n    TimeSpan.FromSeconds(20), \"late\");", "20 s")
        self.assertReported("SpinWait.SpinUntil(() => done, TimeSpan.FromSeconds(2));", "SpinUntil")
        self.assertFine("await task.WaitAsync(TestLimits.Hang);")
        self.assertFine("await task.WaitAsync(TimeSpan.FromSeconds(30));")
        self.assertFine("await Task.Delay(TimeSpan.FromMilliseconds(5));")

    def test_a_limit_given_as_a_number_of_milliseconds_is_reported(self):
        self.assertReported("Assert.That(gate.Wait(500), Is.True);", "Wait", "0.5 s")
        self.assertReported("SpinWait.SpinUntil(() => done, 2_000);", "SpinUntil", "2 s")
        self.assertReported("if (!process.WaitForExit(5000)) process.Kill();", "WaitForExit", "5 s")
        self.assertFine("Assert.That(process.WaitForExit(30000), Is.True);")
        self.assertFine("Assert.That(gate.Wait(0), Is.True);")
        self.assertFine("Assert.That(gate.Wait(200), Is.False);")
        self.assertFine('string text = string.Join(", ", 5);')

    def test_a_wait_for_what_must_not_happen_may_be_short(self):
        self.assertFine("Assert.That(gate.Wait(TimeSpan.FromMilliseconds(200)), Is.False);")
        self.assertFine("await Assert.ThrowsAsync<TimeoutException>(() => task.WaitAsync(TimeSpan.FromMilliseconds(200)));")

    def test_a_reason_on_the_line_or_before_it_is_accepted(self):
        self.assertFine("// short wait: it is tried again\ngate.Wait(TimeSpan.FromMilliseconds(50));")
        self.assertFine("gate.Wait(TimeSpan.FromMilliseconds(50)); // short wait: it is tried again")
        self.assertReported("// short wait:\ngate.Wait(TimeSpan.FromMilliseconds(50));", "Wait")

    def test_a_limit_given_as_a_number_of_attempts_is_reported(self):
        self.assertReported("for (int i = 0; i < 50 && !done; i++) await Task.Delay(10);", "0.5 s", "TestLimits.UntilAsync")
        self.assertReported("for (int i = 0; i < 50; i++)\n{\n    if (done) break;\n    await Task.Delay(100);\n}", "5 s")
        self.assertReported("for (int i = 0; x is null && i < 200; i++) { await Task.Delay(20); }", "4 s")
        self.assertFine("for (int i = 0; i < 3; i++)\n{\n    await Task.Delay(10);\n}")
        self.assertFine("for (int i = 0; i < 3; i++)\n{\n    Task run = Task.Run(() => { return 1; });\n    await Task.Delay(1);\n}")

    def test_a_limit_with_a_name_is_reported_where_it_gets_its_value(self):
        self.assertReported("TimeSpan timeout = TimeSpan.FromSeconds(5);", "timeout", "5 s")
        self.assertReported("var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);", "deadline", "10 s")
        self.assertFine("TimeSpan timeout = TestLimits.Hang;")
        self.assertFine("TimeSpan length = TimeSpan.FromSeconds(5);")

    def test_an_upper_bound_for_the_time_taken_is_reported(self):
        self.assertReported("Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));", "2 s")
        self.assertFine("Assert.That(watch.Elapsed, Is.LessThan(TestLimits.Hang));")

    def test_comments_and_strings_are_not_code(self):
        self.assertFine('// task.WaitAsync(TimeSpan.FromSeconds(1));\nstring s = "; Assert.ThrowsAsync(x)";')

    def test_the_line_is_the_one_of_the_call(self):
        self.assertEqual([line for line, _ in waits.check("a;\nb;\nc.WaitAsync(TimeSpan.FromSeconds(1));")], [3])


class VerifyTests(unittest.TestCase):
    def test_build_output_and_benchmarks_are_left_out(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ("A/T.cs", "A/obj/T.cs", "Beutl.Benchmarks/T.cs"):
                path = root / "tests" / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("a.WaitAsync(TimeSpan.FromSeconds(1));", encoding="utf-8-sig")
            self.assertEqual([problem.split(":")[0] for problem in waits.verify(root)], ["tests/A/T.cs"])

    def test_no_test_of_the_repository_waits_too_short(self):
        found = waits.verify()
        self.assertEqual(found, [], "\n" + "\n".join(found) + "\nSee tests/README.md, \"Tests that do not fail now and then\".")


if __name__ == "__main__":
    unittest.main()
