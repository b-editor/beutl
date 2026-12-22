using Beutl.Editor.Html;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlVariableUsageTests
{
    private static readonly string[] s_everywhere = ["", "a", "b"];

    // Two clips, a and b, in a root that holds them, and one element that no clip holds.
    private static string Page(
        string a = "", string b = "", string outside = "", string css = "", string body = "", string html = "", string root = "") => $$"""
        <!doctype html>
        <html {{html}}>
        <head><style>{{css}}</style></head>
        <body {{body}}>
        <div id="root" data-composition-id="main" data-width="1920" data-height="1080" data-duration="4" {{root}}>
          <div id="a" class="clip" data-start="0" data-duration="2">{{a}}</div>
          <div id="b" class="clip" data-start="2" data-duration="2">{{b}}</div>
          {{outside}}
        </div>
        </body>
        </html>
        """;

    private static IReadOnlyCollection<string> ClipsOf(string html, string id = "x") => HtmlVariableUsage.Read(html, [id]).ClipsOf(id);

    [TestCase("""<h1 data-var-text="x">One</h1>""")]
    [TestCase("""<img data-var-src="x">""")]
    [TestCase("""<div><section><span data-var="x"></span></section></div>""")]
    [TestCase("""<span data-label='x'></span>""")]
    public void An_attribute_whose_whole_value_is_the_id_ties_the_variable_to_its_clip(string inside)
    {
        Assert.That(ClipsOf(Page(b: inside)), Is.EquivalentTo(new[] { "b" }));
    }

    [Test]
    public void An_attribute_on_the_clip_element_itself_ties_the_variable()
    {
        string html = """
            <html><body data-composition-id="two">
              <h1 id="a" data-start="0" data-duration="2" data-var-text="first">One</h1>
              <h1 id="b" data-start="2" data-duration="2" data-var-text="second">Two</h1>
              <script>
                const v = window.__hyperframes.getVariables();
                document.querySelectorAll('[data-var-text]').forEach(e => { e.textContent = v[e.dataset.varText]; });
              </script>
            </body></html>
            """;

        HtmlVariableUsage usage = HtmlVariableUsage.Read(html, ["first", "second"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(usage.ClipsOf("first"), Is.EquivalentTo(new[] { "a" }));
            Assert.That(usage.ClipsOf("second"), Is.EquivalentTo(new[] { "b" }));
            Assert.That(usage.IsOnlyForOtherClips("first", "a"), Is.False);
            Assert.That(usage.IsOnlyForOtherClips("first", "b"), Is.True);
            Assert.That(usage.IsOnlyForOtherClips("first", ""), Is.True, "The page's own Element draws neither.");
        }
    }

    [TestCase("""<p id="x"></p>""")]
    [TestCase("""<p class="x"></p>""")]
    [TestCase("""<p data-start="x" data-duration="x" data-track-index="x"></p>""")]
    [TestCase("""<p data-composition-id="x" data-composition-src="x"></p>""")]
    [TestCase("""<input type="x">""")]
    [TestCase("""<p data-var-text="x y"></p>""")]
    public void Names_and_times_of_elements_are_not_ties(string inside)
    {
        Assert.That(ClipsOf(Page(a: inside)), Is.Empty);
    }

    [Test]
    public void The_declaration_is_not_a_tie()
    {
        string html = Page(html: """data-composition-variables='[{"id":"x","type":"string"}]'""", a: """<p data-var="x"></p>""");

        Assert.That(ClipsOf(html), Is.EquivalentTo(new[] { "a" }));
    }

    [Test]
    public void A_reference_in_a_style_attribute_ties_the_variable()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClipsOf(Page(a: """<p style="color: var(--x)"></p>""")), Is.EquivalentTo(new[] { "a" }));
            Assert.That(ClipsOf(Page(a: """<p style="color: var( --x , red )"></p>""")), Is.EquivalentTo(new[] { "a" }));
            Assert.That(ClipsOf(Page(a: """<p style="color: var(--y, var(--x))"></p>""")), Is.EquivalentTo(new[] { "a" }));
            Assert.That(ClipsOf(Page(b: """<svg><rect fill="var(--x)"/></svg>""")), Is.EquivalentTo(new[] { "b" }));
            Assert.That(ClipsOf(Page(a: """<p style="color: var(--xx)"></p>""")), Is.Empty);
        }
    }

    [TestCase("#a .title { color: var(--x); }")]
    [TestCase(".title { color: var(--x) }")]
    [TestCase("h1 { border: 1px solid var(--x) }")]
    [TestCase("#a > h1 { --accent: var(--x); }")]
    [TestCase("h1.title::before { content: \"\"; background: var(--x); }")]
    [TestCase("h1:hover:not(.a, .b) { color: var(--x) }")]
    [TestCase("p ~ h1 { color: var(--x) }")]
    [TestCase("#a { & .title { color: var(--x); } }")]
    [TestCase("@media (min-width: 1px) { .title { color: var(--x) } }")]
    [TestCase("#a { @supports (display: grid) { h1 { color: var(--x) } } }")]
    [TestCase("body .title, html h1 { color: var(--x) }")]
    [TestCase("h1[data-n^=\"1\"] { color: var(--x) }")]
    [TestCase("/* a comment with var(--y) */ .title { color: var(--x) }")]
    [TestCase(".title { content: \"/*\"; color: var(--x) }")]
    public void A_style_rule_ties_the_variable_to_the_clips_of_the_elements_it_matches(string css)
    {
        string html = Page(css: css, a: """<p></p><h1 class="title" data-n="12">One</h1>""", b: "<h2>Two</h2>");

        Assert.That(ClipsOf(html), Is.EquivalentTo(new[] { "a" }));
    }

    [TestCase(":root { color: var(--x) }")]
    [TestCase("html { color: var(--x) }")]
    [TestCase("body.dark { color: var(--x) }")]
    [TestCase("* { color: var(--x) }")]
    [TestCase("#root { --brand: var(--x) }")]
    [TestCase("[data-composition-id=\"main\"] { color: var(--x) }")]
    public void A_rule_for_what_holds_the_clips_is_for_the_page_and_every_clip(string css)
    {
        Assert.That(ClipsOf(Page(css: css)), Is.EquivalentTo(s_everywhere));
    }

    [TestCase("@keyframes pulse { from { color: var(--x) } to { color: red } }")]
    [TestCase("@font-face { font-family: f; src: var(--x) }")]
    [TestCase(".made-by-a-script { color: var(--x) }")]
    [TestCase(".w-1\\/2 { color: var(--x) }")]
    [TestCase("#a li { color: var(--x) }")]
    public void A_rule_that_does_not_say_which_elements_it_is_for_is_for_all(string css)
    {
        Assert.That(ClipsOf(Page(css: css, b: """<p style="color: var(--x)"></p>""")), Is.EquivalentTo(s_everywhere));
    }

    [Test]
    public void Nesting_that_multiplies_a_selector_is_not_expanded()
    {
        // Each level puts the whole selector of the level above it in twenty times: expanded, the last would not fit in memory.
        string css = string.Concat(Enumerable.Repeat("& & & & & & & & & & & & & & & & & & & & { ", 14))
            + "color: var(--x)" + new string('}', 14);

        Assert.That(ClipsOf(Page(css: $".title {{ {css} }}", a: """<p class="title"></p>""")), Is.EquivalentTo(s_everywhere));
    }

    [Test]
    public void A_selector_longer_than_is_read_is_for_all()
    {
        string name = new('n', 600);

        // The compound that repeats the class eight times would still match the clip's element.
        string html = Page(css: $".{name} {{ &&&&&&&& {{ color: var(--x) }} }}", a: $"""<p class="{name}"></p>""");

        Assert.That(ClipsOf(html), Is.EquivalentTo(s_everywhere));
    }

    [Test]
    public void Rules_past_the_work_a_page_may_take_are_for_all()
    {
        // Five thousand selectors that each look through three thousand elements.
        string css = string.Concat(Enumerable.Range(0, 5000).Select(i => $"div[data-k=\"{i}\"] {{ color: var(--y) }}\n"))
            + ".mine div { color: var(--x) }";
        string html = Page(css: css, a: """<p class="mine"><div></div></p>""", b: string.Concat(Enumerable.Repeat("<div></div>", 3000)));

        Assert.That(HtmlVariableUsage.Read(html, ["x", "y"]).ClipsOf("x"), Is.EquivalentTo(s_everywhere));
    }

    [Test]
    public void Looking_through_the_ancestors_of_a_deep_page_is_work_too()
    {
        // Each of these selectors looks through up to a thousand ancestors of each of a thousand elements before it fails.
        string deep = string.Concat(Enumerable.Repeat("<div>", 1000)) + string.Concat(Enumerable.Repeat("</div>", 1000));
        string css = string.Concat(Enumerable.Range(0, 60).Select(i => $".none{i} div {{ color: var(--y) }}\n"))
            + ".mine div { color: var(--x) }";
        string html = Page(css: css, a: """<div class="mine"><div></div></div>""", b: deep);

        Assert.That(HtmlVariableUsage.Read(html, ["x", "y"]).ClipsOf("x"), Is.EquivalentTo(s_everywhere));
    }

    [Test]
    public void Tying_many_variables_to_many_clips_is_work_too()
    {
        const int Count = 500;
        string[] names = [.. Enumerable.Range(0, 200).Select(i => $"v{i}")];
        string clips = string.Concat(Enumerable.Range(0, Count).Select(i => $"""<div id="c{i}" data-start="{i}"><p></p></div>"""));
        // The same selector over again: what it matches is kept, and tying it to every clip is not.
        string css = string.Concat(Enumerable.Repeat($"p {{ a: {string.Concat(names.Select(name => $"var(--{name}) "))} }}\n", 250))
            + "#c0 p { color: var(--x) }";
        string html = $"""<style>{css}</style><body data-composition-id="m">{clips}</body>""";

        Assert.That(HtmlVariableUsage.Read(html, [.. names, "x"]).ClipsOf("x"), Has.Count.EqualTo(Count + 1));
    }

    [TestCase("""const t = variables.x;""")]
    [TestCase("""const t = variables?.x;""")]
    [TestCase("""const t = variables["x"];""")]
    [TestCase("""const t = variables['x'];""")]
    [TestCase("""const key = `x`;""")]
    [TestCase("""const { x } = window.__hyperframes.getVariables();""")]
    [TestCase("""const { y, x: heading } = variables;""")]
    [TestCase("""el.textContent = `Hello ${variables.x}`;""")]
    [TestCase("""el.style.color = 'var(--x)';""")]
    [TestCase("""getComputedStyle(el).getPropertyValue('--x');""")]
    [TestCase("""el.style.cssText = `color: var(--x); width: ${w}px`;""")]
    [TestCase("""const re = /"/g; el.style.color = "var(--x)";""")]
    [TestCase("""s = s.replace(/[/']/g, ""); el.style.color = 'var(--x)';""")]
    [TestCase("""const has = s => { return /"/.test(s) }; el.textContent = variables.x;""")]
    [TestCase("""const half = total / 2, name = "var(--x)", quarter = total / 4;""")]
    [TestCase("// a note that ends with a carriage return\rconst t = variables.x;")]
    [TestCase("""el.textContent = `${JSON.stringify({ value: variables.x })}`;""")]
    [TestCase("""list.innerHTML = `<ul>${items.map(i => `<li>${i}</li>`).join(variables.x)}</ul>`;""")]
    [TestCase("""el.textContent = `It's ${variables.x}'s`;""")]
    [TestCase("""el.textContent = `${format("}", variables.x)}`;""")]
    [TestCase("""el.textContent = `${a ? `${b}` : '`'}` + variables.x;""")]
    [TestCase("""const quoted = text.replace(/"/g, '') + variables.x;""")]
    public void A_script_inside_a_clip_ties_the_variables_it_names(string script)
    {
        Assert.That(ClipsOf(Page(a: $"<script>{script}</script>")), Is.EquivalentTo(new[] { "a" }));
    }

    [TestCase("""document.querySelector('.x');""")]
    [TestCase("""// reads variables.x""")]
    [TestCase("""/* variables.x */""")]
    [TestCase("""// el.style.color = 'var(--x)';""")]
    [TestCase("""/* var(--x) */""")]
    [TestCase("""const re = /variables.x/g;""")]
    [TestCase("""const xs = [...x];""")]
    [TestCase("""const t = variables.xx + variables.x2 + 'x y';""")]
    [TestCase("""el.textContent = `see variables.x ${1 + 2}`;""")]
    [TestCase("""const t = `${'.x'}`;""")]
    public void A_script_that_only_mentions_the_letters_does_not_tie_the_variable(string script)
    {
        Assert.That(ClipsOf(Page(a: $"<script>{script}</script>")), Is.Empty);
    }

    [Test]
    public void A_script_outside_every_clip_ties_nothing()
    {
        string html = Page(outside: "<script>document.body.style.background = variables.x;</script>");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClipsOf(html), Is.Empty);
            Assert.That(HtmlVariableUsage.Read(html, ["x"]).IsOnlyForOtherClips("x", "a"), Is.False);
            Assert.That(HtmlVariableUsage.Read(html, ["x"]).IsOnlyForOtherClips("x", ""), Is.False);
        }
    }

    [Test]
    public void A_tie_to_what_holds_the_clips_counts_for_the_page_and_every_clip()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClipsOf(Page(root: """data-var-color="x" """)), Is.EquivalentTo(s_everywhere), "root");
            Assert.That(ClipsOf(Page(body: """style="background: var(--x)" """)), Is.EquivalentTo(s_everywhere), "body");
            Assert.That(ClipsOf(Page(html: """data-theme="x" """)), Is.EquivalentTo(s_everywhere), "html");
            Assert.That(
                ClipsOf("""<body data-composition-id="m"><div data-var="x"><p id="a" data-start="0"></p></div><p id="b" data-start="1"></p></body>"""),
                Is.EquivalentTo(s_everywhere),
                "a wrapper that holds a clip");
        }
    }

    [Test]
    public void A_tie_outside_every_clip_counts_for_the_page_alone()
    {
        string html = Page(outside: """<h1 data-var-text="x">Title</h1>""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClipsOf(html), Is.EquivalentTo(new[] { "" }));
            Assert.That(HtmlVariableUsage.Read(html, ["x"]).IsOnlyForOtherClips("x", "a"), Is.True);
            Assert.That(HtmlVariableUsage.Read(html, ["x"]).IsOnlyForOtherClips("x", ""), Is.False);
        }
    }

    [Test]
    public void A_variable_that_two_clips_name_stays_with_both()
    {
        string html = Page(a: """<p data-var="x"></p>""", b: """<p style="color: var(--x)"></p>""", css: "#note { color: red }");

        Assert.That(ClipsOf(html), Is.EquivalentTo(new[] { "a", "b" }));
    }

    [Test]
    public void The_content_of_a_template_is_where_the_template_is_or_anywhere()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClipsOf(Page(a: """<template><p data-var="x"></p></template>""")), Is.EquivalentTo(new[] { "a" }));
            Assert.That(ClipsOf(Page(outside: """<template><p data-var="x"></p></template>""")), Is.EquivalentTo(s_everywhere));
        }
    }

    [Test]
    public void An_element_that_repeats_the_id_of_a_clip_is_part_of_the_page()
    {
        string html = Page(outside: """<div id="a" data-start="1"><p data-var="x"></p></div>""");

        Assert.That(ClipsOf(html), Is.EquivalentTo(new[] { "" }));
    }

    [Test]
    public void A_clip_that_the_page_does_not_have_keeps_every_variable()
    {
        HtmlVariableUsage usage = HtmlVariableUsage.Read(Page(a: """<p data-var="x"></p>"""), ["x"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(usage.IsOnlyForOtherClips("x", "b"), Is.True);
            Assert.That(usage.IsOnlyForOtherClips("x", "gone"), Is.False);
            Assert.That(usage.IsOnlyForOtherClips("undeclared", "b"), Is.False);
        }
    }

    [Test]
    public void Each_variable_is_read_on_its_own()
    {
        string html = Page(
            a: """<h1 data-var-text="first"></h1><img data-var-src="logo">""",
            b: """<p data-var="road1"></p>""",
            css: ".clip { color: var(--accent) }");

        HtmlVariableUsage usage = HtmlVariableUsage.Read(html, ["first", "logo", "road1", "accent", "unused"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(usage.ClipsOf("first"), Is.EquivalentTo(new[] { "a" }));
            Assert.That(usage.ClipsOf("logo"), Is.EquivalentTo(new[] { "a" }));
            Assert.That(usage.ClipsOf("road1"), Is.EquivalentTo(new[] { "b" }));
            Assert.That(usage.ClipsOf("accent"), Is.EquivalentTo(new[] { "a", "b" }));
            Assert.That(usage.ClipsOf("unused"), Is.Empty);
        }
    }

    [TestCase("")]
    [TestCase("<")]
    [TestCase("<div id=\"a\" data-start=\"0\" data-var=\"x\"")]
    [TestCase("<style>.a { color: var(--x)</style><div id=\"a\" data-start=\"0\">")]
    [TestCase("<style>} { ; var(--x) @media</style>")]
    [TestCase("<div id=\"a\" data-start=\"0\"><script>const s = 'unterminated; /* also</script>")]
    [TestCase("<p style=\"var(--\" data-var=x></p></p></div>")]
    [TestCase("<div id=\"a\" data-start=\"0\"><script>`${ { ` ${</script>")]
    [TestCase("<div id=\"a\" data-start=\"0\"><script>} }} ' \\</script>")]
    public void Broken_html_is_read_as_far_as_it_goes(string html)
    {
        Assert.DoesNotThrow(() => HtmlVariableUsage.Read(html, ["x"]).IsOnlyForOtherClips("x", "a"));
    }

    [Test]
    public void No_declared_variable_reads_nothing()
    {
        Assert.That(HtmlVariableUsage.Read(Page(a: """<p data-var="x"></p>"""), []), Is.SameAs(HtmlVariableUsage.None));
    }
}
