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
        a abbr acronym address area article aside b bdi big blockquote body br caption center cite code col colgroup data dd del details
        dfn dir div dl dt em figcaption figure font footer h1 h2 h3 h4 h5 h6 head header hr html i img ins kbd label li main map mark menu
        menuitem meter nav ol p pre progress q rp rt ruby s samp section small span strike strong sub summary sup table tbody td tfoot th
        thead time tr tt u ul var wbr
        """;

    private const string FinishedQuizTags = "datalist input optgroup option output select textarea";

    private const string Attributes = """
        abbr accept accesskey align alt autocomplete autosave axis bgcolor border cellpadding cellspacing challenge char charoff charset
        checked cite clear color cols colspan compact coords datetime dir disabled draggable dropzone for frame headers height high href
        hreflang hspace ismap keytype label lang list longdesc low max maxlength media min multiple name nohref noshade novalidate nowrap
        open optimum pattern placeholder prompt pubdate radiogroup readonly rel required rev reversed rows rowspan rules scope selected
        shape size span spellcheck src start step style summary tabindex target title type usemap valign value vspace width wrap
        """;

    private const string Styles = """
        align-content align-items align-self all animation animation-delay animation-direction animation-duration animation-fill-mode
        animation-iteration-count animation-name animation-play-state animation-timing-function backface-visibility background
        background-attachment background-blend-mode background-clip background-color background-image background-origin
        background-position background-position-x background-position-y background-repeat background-repeat-x background-repeat-y
        background-size border border-bottom border-bottom-color border-bottom-left-radius border-bottom-right-radius border-bottom-style
        border-bottom-width border-collapse border-color border-image border-image-outset border-image-repeat border-image-slice
        border-image-source border-image-width border-left border-left-color border-left-style border-left-width border-radius
        border-right border-right-color border-right-style border-right-width border-spacing border-style border-top border-top-color
        border-top-left-radius border-top-right-radius border-top-style border-top-width border-width box-decoration-break box-shadow
        box-sizing break-after break-before break-inside caption-side caret-color clear clip color column-count column-fill column-gap
        column-rule column-rule-color column-rule-style column-rule-width column-span column-width columns content counter-increment
        counter-reset cursor direction display empty-cells filter flex flex-basis flex-direction flex-flow flex-grow flex-shrink flex-wrap
        float font font-family font-feature-settings font-kerning font-language-override font-size font-size-adjust font-stretch
        font-style font-synthesis font-variant font-variant-alternates font-variant-caps font-variant-east-asian font-variant-ligatures
        font-variant-numeric font-variant-position font-weight gap grid grid-area grid-auto-columns grid-auto-flow grid-auto-rows
        grid-column grid-column-end grid-column-gap grid-column-start grid-gap grid-row grid-row-end grid-row-gap grid-row-start
        grid-template grid-template-areas grid-template-columns grid-template-rows hanging-punctuation height hyphens image-rendering
        isolation justify-content letter-spacing line-break line-height list-style list-style-image list-style-position list-style-type
        margin margin-bottom margin-left margin-right margin-top mask mask-clip mask-composite mask-image mask-mode mask-origin
        mask-position mask-repeat mask-size mask-type max-height max-width min-height min-width mix-blend-mode object-fit object-position
        opacity order orphans outline outline-color outline-offset outline-style outline-width overflow overflow-wrap overflow-x
        overflow-y padding padding-bottom padding-left padding-right padding-top page-break-after page-break-before page-break-inside
        perspective perspective-origin pointer-events quotes resize row-gap scroll-behavior tab-size table-layout text-align
        text-align-last text-combine-upright text-decoration text-decoration-color text-decoration-line text-decoration-skip
        text-decoration-style text-indent text-justify text-orientation text-overflow text-shadow text-transform text-underline-position
        transform transform-origin transform-style transition transition-delay transition-duration transition-property
        transition-timing-function unicode-bidi unicode-range user-select vertical-align visibility white-space widows width word-break
        word-spacing word-wrap writing-mode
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
    [InlineData("""<a name="x" href="mailto:a@example.org">a</a><img name="body" alt="b">""", """<a name="x" href="mailto:a@example.org">a</a><img alt="b">""")]
    public void What_never_reaches_a_client(string html, string clean)
    {
        var files = new CampusVirtualFiles(null!, Options.Create(new CampusVirtualOptions { BaseUrl = LabFixtures.Site }), TimeProvider.System);
        Assert.Equal(clean, files.CleanHtml(Guid.Empty, 3, html));
    }
}
