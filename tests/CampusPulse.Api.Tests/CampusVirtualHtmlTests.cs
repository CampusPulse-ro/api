using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>
/// What Campus Virtual's HTML may contain once it is cleaned (CampusPulse-ro/api#237). <see cref="CampusVirtualFiles.Allowing"/> starts
/// from the library's default lists, so an update of the library can change them. Here they are as they were looked at: when this fails
/// after an update, look at what it names, then change the list here, or take the new one out in <c>Allowing</c>.
/// </summary>
public sealed class CampusVirtualHtmlTests
{
    private const string Tags = """
        a abbr acronym address article aside b bdi big blockquote body br caption center cite code col colgroup data dd del details dfn
        dir div dl dt em figcaption figure font footer h1 h2 h3 h4 h5 h6 head header hr html i img ins kbd label li main mark menu
        menuitem meter nav ol p pre progress q rp rt ruby s samp section small span strike strong sub summary sup table tbody td tfoot th
        thead time tr tt u ul var wbr
        """;

    private const string FinishedQuizTags = "datalist input optgroup option output select textarea";

    private const string Attributes = """
        abbr accept accesskey align alt autocomplete autosave axis bgcolor border cellpadding cellspacing challenge char charoff charset
        checked cite clear color cols colspan compact coords datetime dir disabled draggable dropzone frame headers height high href
        hreflang hspace ismap keytype label lang list longdesc low max maxlength media min multiple nohref noshade novalidate nowrap open
        optimum pattern placeholder prompt pubdate radiogroup readonly rel required rev reversed rows rowspan rules scope selected shape
        size span spellcheck src start step style summary tabindex target title type valign value vspace width wrap
        """;

    private const string Styles = """
        align-content align-items align-self all background background-attachment background-blend-mode background-clip background-color
        background-image background-origin background-position background-position-x background-position-y background-repeat
        background-repeat-x background-repeat-y background-size border border-bottom border-bottom-color border-bottom-left-radius
        border-bottom-right-radius border-bottom-style border-bottom-width border-collapse border-color border-image border-image-outset
        border-image-repeat border-image-slice border-image-source border-image-width border-left border-left-color border-left-style
        border-left-width border-radius border-right border-right-color border-right-style border-right-width border-spacing border-style
        border-top border-top-color border-top-left-radius border-top-right-radius border-top-style border-top-width border-width
        box-decoration-break box-shadow box-sizing break-after break-before break-inside caption-side caret-color clear clip color
        column-count column-fill column-gap column-rule column-rule-color column-rule-style column-rule-width column-span column-width
        columns content counter-increment counter-reset cursor direction display empty-cells filter flex flex-basis flex-direction
        flex-flow flex-grow flex-shrink flex-wrap float font font-family font-feature-settings font-kerning font-language-override
        font-size font-size-adjust font-stretch font-style font-synthesis font-variant font-variant-alternates font-variant-caps
        font-variant-east-asian font-variant-ligatures font-variant-numeric font-variant-position font-weight gap grid grid-area
        grid-auto-columns grid-auto-flow grid-auto-rows grid-column grid-column-end grid-column-gap grid-column-start grid-gap grid-row
        grid-row-end grid-row-gap grid-row-start grid-template grid-template-areas grid-template-columns grid-template-rows
        hanging-punctuation height hyphens image-rendering isolation justify-content letter-spacing line-break line-height list-style
        list-style-image list-style-position list-style-type margin margin-bottom margin-left margin-right margin-top mask mask-clip
        mask-composite mask-image mask-mode mask-origin mask-position mask-repeat mask-size mask-type max-height max-width min-height
        min-width mix-blend-mode object-fit object-position opacity order orphans outline outline-color outline-offset outline-style
        outline-width overflow overflow-wrap overflow-x overflow-y padding padding-bottom padding-left padding-right padding-top
        page-break-after page-break-before page-break-inside pointer-events quotes resize row-gap scroll-behavior tab-size table-layout
        text-align text-align-last text-combine-upright text-decoration text-decoration-color text-decoration-line text-decoration-skip
        text-decoration-style text-indent text-justify text-orientation text-overflow text-shadow text-transform text-underline-position
        unicode-bidi unicode-range user-select vertical-align visibility white-space widows width word-break word-spacing word-wrap
        writing-mode
        """;

    /// <summary>"" when they are the same, else what is new and what is gone.</summary>
    private static string Difference(string looked, IEnumerable<string> now)
    {
        var (before, after) = (looked.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase), now.ToHashSet(StringComparer.OrdinalIgnoreCase));
        var (added, gone) = (after.Except(before).Order(StringComparer.Ordinal).ToList(), before.Except(after).Order(StringComparer.Ordinal).ToList());
        return (added.Count > 0 ? $"allowed now: {string.Join(' ', added)}. " : "") + (gone.Count > 0 ? $"no longer allowed: {string.Join(' ', gone)}." : "");
    }

    [Fact]
    public void Only_what_was_looked_at_is_allowed()
    {
        var page = CampusVirtualFiles.Allowing();
        Assert.Equal("", Difference(Tags, page.AllowedTags));
        Assert.Equal("", Difference(Attributes, page.AllowedAttributes));
        Assert.Equal("", Difference(Styles, page.AllowedCssProperties));
        Assert.Equal("", Difference("http https mailto", page.AllowedSchemes));
        Assert.Empty(page.AllowedClasses);
        Assert.Equal((false, false, false), (page.AllowDataAttributes, page.AllowCssCustomProperties, page.KeepChildNodes));

        var quiz = CampusVirtualFiles.Allowing(keepGaps: true, keepControls: true);
        Assert.Equal("", Difference($"{Tags} {FinishedQuizTags}", quiz.AllowedTags));
        Assert.Equal("", Difference($"{Attributes} {QuizQuestionHtml.GapAttribute}", quiz.AllowedAttributes));
        Assert.Equal("", Difference(Styles, quiz.AllowedCssProperties));
    }

    [Theory]
    [InlineData("""<p id="root" class="app" data-x="1" role="button" aria-label="x" onclick="x()">Text</p>""", "<p>Text</p>")]
    [InlineData("""<p>a</p><style>body { display: none }</style>""", "<p>a</p>")]
    [InlineData("""<p>a</p><svg><a xlink:href="javascript:x()"><text>x</text></a></svg><math><mtext>x</mtext></math>""", "<p>a</p>")]
    [InlineData("""<p>a</p><iframe src="https://example.org"></iframe><object data="x"></object><embed src="x"><script>x()</script>""", "<p>a</p>")]
    [InlineData("""<base href="https://example.org/"><meta http-equiv="refresh" content="0"><link rel="stylesheet" href="x.css"><p>a</p>""", "<p>a</p>")]
    [InlineData("""<a name="x" href="mailto:a@example.org">a</a><img name="createElement" alt="b"><p name="y">c</p>""", """<a href="mailto:a@example.org">a</a><img alt="b"><p>c</p>""")]
    [InlineData("""<img usemap="#m" alt="b"><map name="m"><area href="https://example.org"><p>a</p></map>""", """<img alt="b"><p>a</p>""")]
    [InlineData("""<p style="transform: scale(9); animation: x 1s; transition: all 1s; color: red">a</p>""", """<p style="color: rgba(255, 0, 0, 1)">a</p>""")]
    public void What_never_reaches_a_client(string html, string clean)
    {
        var files = new CampusVirtualFiles(null!, Options.Create(new CampusVirtualOptions { BaseUrl = LabFixtures.Site }), TimeProvider.System);
        Assert.Equal(clean, files.CleanHtml(Guid.Empty, 3, html));
    }

    private static string Clean(string html) =>
        new CampusVirtualFiles(null!, Options.Create(new CampusVirtualOptions { BaseUrl = LabFixtures.Site }), TimeProvider.System).CleanHtml(Guid.Empty, 3, html);

    /// <summary>A client draws as many columns as a cell says (api#243).</summary>
    [Theory]
    [InlineData("4294967295", "1", "1")]
    [InlineData("2147483647", "50", "1000")]
    [InlineData("1001", "50", "1000")]
    [InlineData("80", "50", "80")]
    [InlineData("50", "50", "50")]
    [InlineData("3", "3", "3")]
    [InlineData("0", "1", "1")]
    [InlineData("-2", "1", "1")]
    [InlineData("x", "1", "1")]
    public void A_cell_covers_at_most_fifty_columns_and_a_thousand_rows(string written, string columns, string rows) =>
        Assert.Equal($"""<table><colgroup span="{columns}"></colgroup><tbody><tr><td colspan="{columns}" rowspan="{rows}">a</td></tr></tbody></table>""",
            Clean($"""<table><colgroup span="{written}"></colgroup><tr><td colspan="{written}" rowspan="{written}">a</td></tr></table>"""));

    [Theory]
    [InlineData("margin: -140px 0 0 -16px; color: red", "margin-right: 0; margin-bottom: 0; color: rgba(255, 0, 0, 1)")]
    [InlineData("margin-top: -5em", null)]
    [InlineData("margin-top: calc(1px - 9em); margin-left: 4px", "margin-left: 4px")]
    [InlineData("margin: 0 auto", "margin: 0 auto")]
    // A string that says the same isn't a margin, and what stands beside it stays what it was.
    [InlineData("""font-family: 'x;margin:-1px'; quotes: '; position: fixed; ' 'y'""", """font-family: "x;margin:-1px"; quotes: "; position: fixed; " "y"; """)]
    public void No_margin_pulls_a_box_out_of_its_place(string style, string? left)
    {
        var clean = Clean($"""<p style="{style}">a</p>""");
        var parsed = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(clean).QuerySelector("p")!.GetAttribute("style");
        Assert.Equal(left?.Trim().TrimEnd(';').Replace(" ", "", StringComparison.Ordinal) ?? "", (parsed ?? "").Trim().TrimEnd(';').Replace(" ", "", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(CampusVirtualFiles.MaxDepth)]
    [InlineData(400)]
    public void What_lies_too_deep_stays_as_text(int depth)
    {
        var clean = Clean(string.Concat(Enumerable.Repeat("<div>", depth)) + "<b>deep</b> down" + string.Concat(Enumerable.Repeat("</div>", depth)) + "<p>After</p>");
        var levels = Math.Min(depth, CampusVirtualFiles.MaxDepth);
        Assert.Equal(string.Concat(Enumerable.Repeat("<div>", levels)) + (depth < CampusVirtualFiles.MaxDepth ? "<b>deep</b> down" : "deep down")
            + string.Concat(Enumerable.Repeat("</div>", levels)) + "<p>After</p>", clean);
    }

    /// <summary>A phone draws every element of a text at once (api#275): after five thousand it says where the rest is.</summary>
    [Fact]
    public void A_text_of_more_than_five_thousand_elements_ends_with_where_the_rest_is()
    {
        string Paragraphs(int n) => string.Concat(Enumerable.Range(1, n).Select(i => $"<p>{i}</p>"));
        Assert.Equal(Paragraphs(CampusVirtualFiles.MaxElements), Clean(Paragraphs(CampusVirtualFiles.MaxElements)));
        Assert.Equal(Paragraphs(CampusVirtualFiles.MaxElements) + CampusVirtualFiles.Rest, Clean(Paragraphs(CampusVirtualFiles.MaxElements + 1) + "more text"));

        // In the middle of a table: what is open is closed, and signs in attributes and texts aren't elements.
        const string row = """<tr><td title="a &lt;b&gt; > c">1 &lt; 2<br>x</td></tr>""";
        var clean = Clean($"<div><table><tbody>{string.Concat(Enumerable.Repeat(row, 2000))}</tbody></table></div><p>After</p>");
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(clean);
        Assert.Equal(clean, document.Body!.InnerHtml);
        Assert.Equal((1666, 1666), (document.QuerySelectorAll("tr").Length, document.QuerySelectorAll("td").Length)); // 3 + 1,665 × 3 + 2
        Assert.EndsWith("</tr></tbody></table></div>" + CampusVirtualFiles.Rest, clean, StringComparison.Ordinal);
        Assert.DoesNotContain("After", clean, StringComparison.Ordinal);
    }

    /// <summary>Formatting that is never closed would be repeated in every paragraph (api#275): hundreds of it go, the words stay. A few, or as many that are
    /// closed, are a text like any other.</summary>
    [Fact]
    public void Formatting_that_is_never_closed_doesnt_multiply()
    {
        var paragraphs = string.Concat(Enumerable.Repeat("<p>x</p>", 4000));
        string Open(int n) => string.Concat(Enumerable.Range(1, n).Select(i => $"""<font color="#{i:000000}">"""));
        Assert.Equal("<p></p>" + paragraphs, Clean("<p>" + Open(200) + "</p>" + paragraphs));
        Assert.Equal(3 * 3, Clean("<p>" + Open(3) + "a</p><p>b</p><p>c</p>").Split("<font").Length - 1);
        Assert.Equal(300, Clean(string.Concat(Enumerable.Repeat("<p><b>a</b> b</p>", 300))).Split("<b>").Length - 1);
    }

    /// <summary>Where the parser itself stops nesting: still no deeper, and nothing is lost of what is read.</summary>
    [Fact]
    public void A_page_of_thousands_of_levels_has_fifty()
    {
        string Levels(int n) => string.Concat(Enumerable.Repeat("<div>", n)) + "<b>deep</b> down";
        var clean = Clean(Levels(CampusVirtualFiles.MaxElements - 1));
        Assert.Equal(CampusVirtualFiles.MaxDepth, clean.Split("<div>").Length - 1);
        Assert.Contains("deep", clean, StringComparison.Ordinal);
        Assert.Contains("down", clean, StringComparison.Ordinal);

        clean = Clean("<p>First</p>" + Levels(20_000));
        Assert.Equal(CampusVirtualFiles.MaxDepth, clean.Split("<div>").Length - 1);
        Assert.StartsWith("<p>First</p>", clean, StringComparison.Ordinal);
        Assert.EndsWith(CampusVirtualFiles.Rest, clean, StringComparison.Ordinal);
    }

    /// <summary>An address with a way up in it, however it is written, is not asked for with the student's token (api#243).</summary>
    [Theory]
    [InlineData("/pluginfile.php/1/mod_page/content/../../../login/index.php")]
    [InlineData("/pluginfile.php/1/mod_page/content/%2e%2e/%2E%2e/x")]
    [InlineData("/pluginfile.php/1/mod_page/content/%252e%252e/x")]
    [InlineData("/pluginfile.php/1/mod_page/content/..%2f..%2fx")]
    [InlineData("/pluginfile.php/1/mod_page/content/..\\x")]
    [InlineData("/pluginfile.php/1/mod_page/./x")]
    public void A_files_address_has_no_way_up_in_it(string path)
    {
        var files = new CampusVirtualFiles(null!, Options.Create(new CampusVirtualOptions { BaseUrl = LabFixtures.Site }), TimeProvider.System);
        Assert.Null(files.SitePathOf(LabFixtures.Site + path));
        Assert.NotNull(files.SitePathOf(LabFixtures.Site + "/pluginfile.php/1/mod_page/content/1/notes..v2.%20final.pdf"));
    }
}
