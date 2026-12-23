using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>An address from Campus Virtual goes out as a link of its own only when it is a web page's (CampusPulse-ro/api#239).</summary>
public sealed class WebAddressTests
{
    public static readonly TheoryData<string> NotWebPages =
    [
        "javascript:alert(1)", " JavaScript:alert(1)", "java\tscript:alert(1)", "data:text/html,<b>x</b>", "file:///etc/hosts", "ftp://example.org/x", "intent://x#Intent;end",
        "tel:112", "mailto:a@example.org", "www.example.org", "/user/profile.php", "//example.org/x", "https://", "http:///x", "", " ",
    ];

    [Theory]
    [InlineData("https://example.org/a?b=c#d")]
    [InlineData("HTTP://Example.org")]
    [InlineData("  https://example.org/ă î  ")]
    public void A_web_address_goes_out_as_it_was_written(string address) => Assert.Equal(address.Trim(), WebAddress.Of(address));

    [Theory]
    [MemberData(nameof(NotWebPages))]
    public void Nothing_else_goes_out_as_a_link(string address)
    {
        Assert.Null(WebAddress.Of(address));
        Assert.Null(Links.Of(address));

        var deadline = Assert.Single(Activities.ParseDeadlines(JsonSerializer.SerializeToElement(new
        {
            events = new[] { new { id = 1, name = "Lab 3 is due", activityname = "Lab 3", modulename = "assign", instance = 84, eventtype = "due", timesort = 1765000000, url = address } },
        })));
        Assert.Equal((null, 84L, "Lab 3"), (deadline.Url, deadline.Cmid, deadline.ActivityName));

        var popup = CampusVirtualPopup.Of(JsonSerializer.SerializeToElement(new
        {
            id = 900,
            component = "moodle",
            eventtype = "x",
            subject = "Something new",
            contexturl = address,
            contexturlname = "Programming",
            timecreated = 1765000000,
        }));
        var notice = CampusVirtualNotices.Of(popup, null, DateTimeOffset.UnixEpoch)!;
        Assert.Equal(("Something new", (string?)null), (notice.Title.En, notice.Target));
    }

    [Fact]
    public void Without_an_address_a_link_item_has_its_name_and_a_databases_field_its_text()
    {
        var sections = LabFixtures.Response("core_course_get_contents", "c1").AsArray();
        var modules = sections.SelectMany(s => s!["modules"]!.AsArray()).ToList();
        var item = modules.First(m => (string?)m!["modname"] == "url")!;
        item["contents"]![0]!["fileurl"] = "javascript:alert(1)";
        var files = new CampusVirtualFiles(null!, Options.Create(new CampusVirtualOptions { BaseUrl = LabFixtures.Site }), TimeProvider.System);
        var contents = new CourseContents(Guid.Empty, 3, LabFixtures.Site, files, new Dictionary<long, CampusVirtualPart>(),
            new Dictionary<long, CampusVirtualItemSeen>(), null, DateTimeOffset.UtcNow).Build(JsonSerializer.SerializeToElement(sections));
        var link = CourseContents.Leaves(contents.Sections).Single(i => i.Cmid == (long)item["id"]!);
        Assert.Null(link.Link);
        Assert.Equal((string?)item["name"], link.Name);

        var fields = LabFeedbackDatabase.Fields();
        var entry = JsonNode.Parse(LabFeedbackDatabase.Element("mod_data_get_entries", "gallery, first page").GetProperty("entries")[1].GetRawText())!;
        entry["contents"]!.AsArray().Single(c => (long)c!["fieldid"]! == 9)!["content"] = "javascript:<b>x</b>";
        var value = DatabaseActivities.ParseEntry(JsonSerializer.SerializeToElement(entry), fields, 3, false, _ => null, html => files.CleanHtml(Guid.Empty, 3, html)).Values.Single(v => v.FieldId == 9);
        Assert.Null(value.Text);
        Assert.Equal("<p>javascript:&lt;b&gt;x&lt;/b&gt;</p>", value.Html);
    }
}
