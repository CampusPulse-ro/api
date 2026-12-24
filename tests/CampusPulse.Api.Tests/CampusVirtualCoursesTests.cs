using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.Tests;

/// <summary>Campus Virtual answers recorded on the test lab (<c>Fixtures/Moodle</c>; fictional people and content).</summary>
public static class LabFixtures
{
    public const string Site = "http://localhost:8095";

    public static JsonNode Response(string function, string? label = null)
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Moodle", function + ".json")))!;
        var call = document["calls"]!.AsArray().First(c => label is null || (string?)c!["label"] == label)!;
        return call["response"]!.DeepClone();
    }

    public static JsonElement Element(string function, string? label = null) => JsonSerializer.SerializeToElement(Response(function, label));

    /// <summary>The lab's courses by id: contents fixtures recorded for C1 (3), C3 (5) and C4 (6).</summary>
    public static readonly Dictionary<long, string> ContentsLabels = new() { [3] = "c1", [5] = "c3", [6] = "c4" };

    public static JsonObject NoAccess() => new()
    {
        ["exception"] = "require_login_exception",
        ["errorcode"] = "requireloginerror",
        ["message"] = "Cursul sau activitatea nu sunt accesibile. (Nu sunteți înscris)",
    };

    /// <summary>Makes <paramref name="moodle"/> answer as the lab does for student1 (Moodle id 3).</summary>
    public static void Use(FakeMoodle moodle, Dictionary<long, JsonNode>? contents = null)
    {
        contents ??= ContentsLabels.ToDictionary(c => c.Key, c => Response("core_course_get_contents", c.Value));
        // A cohort in its fourth year today, whatever today is (the lab's student1 is l_ac_ctien_2023, in year 4 in 2026-2027).
        moodle.Institutions[3] = $"l_ac_ctien_{CourseNames.Term(Timetable.RomanianTime.DateOf(moodle.Now())).StartYear - 3}";
        moodle.Answers["core_enrol_get_users_courses"] = _ => Response("core_enrol_get_users_courses");
        moodle.Answers["core_course_get_courses_by_field"] = fields =>
        {
            var all = Response("core_course_get_courses_by_field");
            if (fields["field"] == "id")
            {
                var id = long.Parse(fields["value"]);
                var courses = all["courses"]!.AsArray();
                foreach (var course in courses.Where(c => (long)c!["id"]! != id).ToList())
                {
                    courses.Remove(course);
                }
            }

            return all;
        };
        moodle.Answers["core_course_get_contents"] = fields =>
        {
            var id = long.Parse(fields["courseid"]);
            if (!contents.TryGetValue(id, out var sections))
            {
                return NoAccess();
            }

            var copy = sections.DeepClone().AsArray();
            if (fields.GetValueOrDefault("options[0][name]") == "cmid")
            {
                var cmid = long.Parse(fields["options[0][value]"]);
                foreach (var section in copy.ToList())
                {
                    var modules = section!["modules"]!.AsArray();
                    foreach (var module in modules.Where(m => (long)m!["id"]! != cmid).ToList())
                    {
                        modules.Remove(module);
                    }
                }
            }

            return copy;
        };
        moodle.Answers["core_course_get_course_module"] = fields =>
        {
            var cmid = long.Parse(fields["cmid"]);
            foreach (var (courseId, sections) in contents)
            {
                if (sections.AsArray().SelectMany(s => s!["modules"]!.AsArray()).FirstOrDefault(m => (long)m!["id"]! == cmid) is { } module)
                {
                    return new JsonObject
                    {
                        ["cm"] = new JsonObject
                        {
                            ["id"] = cmid,
                            ["course"] = courseId,
                            ["modname"] = module["modname"]!.DeepClone(),
                            ["name"] = module["name"]!.DeepClone(),
                            ["instance"] = module["instance"]!.DeepClone(),
                        },
                        ["warnings"] = new JsonArray(),
                    };
                }
            }

            return new JsonObject { ["exception"] = "dml_missing_record_exception", ["errorcode"] = "invalidrecord", ["message"] = "…" };
        };
        moodle.Answers["core_message_get_member_info"] = _ => Response("core_message_get_member_info");
        moodle.Answers["gradereport_user_get_grade_items"] = fields => fields["courseid"] == "3"
            ? Response("gradereport_user_get_grade_items", "c1")
            : new JsonObject { ["exception"] = "moodle_exception", ["errorcode"] = "nopermissiontoviewgrades", ["message"] = "Nu se pot vizualiza notele." };
        moodle.Answers["gradereport_user_get_grades_table"] = _ => Response("gradereport_user_get_grades_table");
        moodle.Answers["mod_page_get_pages_by_courses"] = _ => Response("mod_page_get_pages_by_courses");
        moodle.Answers["mod_forum_get_forums_by_courses"] = fields => new JsonArray([.. Response("mod_forum_get_forums_by_courses").AsArray()
            .Where(f => fields.Any(p => p.Key.StartsWith("courseids[", StringComparison.Ordinal) && p.Value == f!["course"]!.ToString()))
            .Select(f => f!.DeepClone())]);
    }
}

/// <summary>Reading UPT's names, the course parts, links, staff names and the HTML clean-up, without a database.</summary>
public sealed class CampusVirtualCourseRulesTests
{
    [Theory]
    [InlineData("S1-L-AC-CTIEN4-O-SVV", null, 4, 1, true, "SVV")]
    [InlineData("S2-L-AC-CTIEN3-O-DSP", null, 3, 2, true, "DSP")]
    [InlineData("S1-L-AC-CTIEN1-AG", null, 1, 1, false, "AG")]
    [InlineData("S1-L-ETCTI-ENG-2-CTEMM", null, 2, 1, false, "CTEMM")]
    [InlineData("S2-L-MEC-AR2-EFS 4", null, 2, 2, false, "EFS 4")]
    [InlineData("S12-L-AC-CTIEN4-A-PR", null, 4, 12, false, "PR")]
    [InlineData("S1-M-AC-AES2-MS", null, 2, 1, false, "MS")]
    public void Academic_short_names_give_year_semester_and_code(string shortName, string? category, int year, int semester, bool elective, string code)
    {
        var parsed = CourseNames.Parse(shortName, category);
        Assert.Equal((true, (int?)year, (int?)semester, elective, code), (parsed.Academic, parsed.Year, parsed.Semester, parsed.Elective, parsed.Code));
    }

    [Theory]
    [InlineData("CPTEST", "L-AC-CTIEN-4", 4)]
    [InlineData("x", "L-IEE-EE-3-COMUNE", 3)]
    [InlineData("x", "L-MPT-IM-3 - Comune", 3)]
    [InlineData("x", "L-ETCTI-IETCTI-1-A", 1)]
    [InlineData("x", "AC - AES - Automotive Embedded Software - II", 2)]
    [InlineData("stud@upt", "Category 1", null)]
    [InlineData("S12-L-AC-CTI-Soc", null, null)]
    public void Otherwise_the_category_gives_the_year_or_it_is_a_faculty_course(string shortName, string? category, int? year)
    {
        var parsed = CourseNames.Parse(shortName, category);
        Assert.Equal((year is not null, year), (parsed.Academic, parsed.Year));
    }

    [Fact]
    public void The_students_year_comes_from_the_cohort_unless_the_courses_clearly_say_otherwise()
    {
        Assert.Equal(4, CourseNames.YearOfCohort("l_ac_ctien_2023", 2026));
        Assert.Equal(2, CourseNames.YearOfCohort("M_AC_AES_2025", 2026));
        Assert.Null(CourseNames.YearOfCohort("upt", 2026));
        Assert.Null(CourseNames.YearOfCohort(null, 2026));

        Assert.Equal(4, CampusVirtualCourses.StudentYear(4, [4, 4, 4, 1, 3]));
        Assert.Equal(3, CampusVirtualCourses.StudentYear(4, [3, 3, 3, 4, 1])); // a repeated year: the courses win
        Assert.Equal(4, CampusVirtualCourses.StudentYear(4, [3, 3, 4]));
        Assert.Null(CampusVirtualCourses.StudentYear(null, [4, 4, 4]));
    }

    [Theory]
    [InlineData("2026-12-07", 2026, 1)]
    [InlineData("2027-02-28", 2026, 1)]
    [InlineData("2027-03-01", 2026, 2)]
    [InlineData("2027-08-31", 2026, 2)]
    [InlineData("2027-09-01", 2027, 1)]
    public void The_term_follows_UPTs_calendar(string date, int startYear, int semester) =>
        Assert.Equal((startYear, semester), CourseNames.Term(DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("Lecture 1 - Introduction", CampusVirtualPart.Course)]
    [InlineData("Laboratory topics", CampusVirtualPart.Lab)]
    [InlineData("Lab Tests", CampusVirtualPart.Lab)]
    [InlineData("Curs", CampusVirtualPart.Course)]
    [InlineData("Laborator", CampusVirtualPart.Lab)]
    [InlineData("Seminary", CampusVirtualPart.Seminar)]
    [InlineData("Proiect", CampusVirtualPart.Project)]
    [InlineData("Evaluare", CampusVirtualPart.Exam)]
    [InlineData("For the CAD exam", CampusVirtualPart.Exam)]
    [InlineData("Useful Information", null)]
    [InlineData("Homework", null)]
    public void Section_names_say_their_part(string name, CampusVirtualPart? part) => Assert.Equal(part, CourseNames.PartOfSection(name));

    [Theory]
    [InlineData("Course rules", null)] // about the whole course
    [InlineData("Curs 2 - Arhitecturi", CampusVirtualPart.Course)]
    [InlineData("Lab 1 assignment", CampusVirtualPart.Lab)]
    [InlineData("Lab1 report", CampusVirtualPart.Lab)]
    [InlineData("Homework 1", null)]
    [InlineData("Seminar 1 - Exerciții", CampusVirtualPart.Seminar)]
    public void Item_names_say_their_part_more_strictly(string name, CampusVirtualPart? part) => Assert.Equal(part, CourseNames.PartOfItem(name));

    [Theory]
    [InlineData("Week 3", true)]
    [InlineData("Săptămâna 2", true)]
    [InlineData("1 March - 7 March", true)]
    [InlineData("1 martie - 7 martie", true)]
    [InlineData("Lab 1", false)]
    public void Week_sections_are_recognised(string name, bool week) => Assert.Equal(week, CourseNames.IsWeek(name));

    [Fact]
    public void Names_fold_without_diacritics_or_case() => Assert.Equal("masurari stiinta", CourseNames.Fold("Măsurări ȘTIINȚA"));

    [Theory]
    [InlineData("Ș.l. Dr. Ing. T. Testescu", "Teodora Testescu", true)]
    [InlineData("TESTESCU Teodora", "Teodora Testescu", true)]
    [InlineData("Prof. dr. Teodora Testescu", "Teodora Testescu", true)]
    [InlineData("R. Testescu", "Teodora Testescu", false)]
    [InlineData("Prof. Ionescu", "Teodora Testescu", false)]
    public void Timetable_teachers_match_staff_by_surname_and_initial(string teacher, string fullName, bool match) =>
        Assert.Equal(match, StaffNames.Match(teacher, fullName));

    [Fact]
    public void Links_say_their_service()
    {
        var youtube = Links.Of("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=10")!;
        Assert.Equal(("youtube", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ"), (youtube.Service, youtube.EmbedUrl));
        Assert.Equal("youtube", Links.Of("https://youtu.be/dQw4w9WgXcQ")!.Service);
        Assert.Equal("sharepoint", Links.Of("https://uptro.sharepoint.com/sites/x/doc.pptx")!.Service);
        Assert.Equal("onedrive", Links.Of("https://uptro-my.sharepoint.com/personal/a/doc")!.Service);
        foreach (var name in new[] { "https://evilyoutube.com/watch?v=dQw4w9WgXcQ", "https://notzoom.us/j/1", "https://mydropbox.com/x", "https://xsharepoint.com/x" })
        {
            Assert.Null(Links.Of(name)!.Service);
        }

        var other = Links.Of("https://staff.cs.upt.ro/~a/page.html")!;
        Assert.Equal(("staff.cs.upt.ro", (string?)null, (string?)null), (other.Domain, other.Service, other.EmbedUrl));
    }

    private static CampusVirtualFiles Files(string site = LabFixtures.Site) =>
        new(null!, Options.Create(new CampusVirtualOptions { BaseUrl = site }), TimeProvider.System);

    [Fact]
    public void Only_Campus_Virtuals_own_files_are_proxied_and_never_with_a_token()
    {
        var files = Files();
        Assert.Equal("/webservice/pluginfile.php/71/mod_resource/content/0/a.pdf?forcedownload=1",
            files.SitePathOf($"{LabFixtures.Site}/webservice/pluginfile.php/71/mod_resource/content/0/a.pdf?forcedownload=1&token=abc"));
        Assert.Equal("/webservice/pluginfile.php/69/mod_label/intro/logo.svg", files.SitePathOf($"{LabFixtures.Site}/pluginfile.php/69/mod_label/intro/logo.svg"));
        Assert.Null(files.SitePathOf("https://evil.example/webservice/pluginfile.php/71/x.pdf"));
        Assert.Null(files.SitePathOf("http://localhost:8096/webservice/pluginfile.php/71/x.pdf"));
        Assert.Null(files.SitePathOf($"{LabFixtures.Site}/mod/page/view.php?id=43"));
        Assert.Null(files.SitePathOf($"{LabFixtures.Site}/theme/image.php/boost/core/1/u/f1"));

        var user = Guid.NewGuid();
        Assert.NotEqual(CampusVirtualFiles.IdOf(user, "/webservice/pluginfile.php/1/a"), CampusVirtualFiles.IdOf(Guid.NewGuid(), "/webservice/pluginfile.php/1/a"));
        Assert.Equal(CampusVirtualFiles.IdOf(user, "/webservice/pluginfile.php/1/a"), CampusVirtualFiles.IdOf(user, "/webservice/pluginfile.php/1/a"));
    }

    /// <summary>What is shown is content to read: no form, nothing placed over the page. A page written inside a form is still
    /// the page.</summary>
    [Fact]
    public void Html_has_no_forms_and_nothing_placed_over_the_page()
    {
        const string page = """<form action="https://example.org/x" method="post"><fieldset><legend>Lab</legend><p style="position: fixed; top: 0; z-index: 9; color: red">Read <b>this</b></p><script>alert(1)</script><input type="text" name="a"><select><option>1</option></select><textarea>t</textarea><button formaction="https://example.org/y">Send</button></fieldset></form><p contenteditable="true">After</p>""";
        var html = Files().CleanHtml(Guid.NewGuid(), 3, page);
        Assert.Equal("""Lab<p style="color: rgba(255, 0, 0, 1)">Read <b>this</b></p>Send<p>After</p>""", html);

        // A finished attempt's question shows its answers in disabled fields and lists: those stay, still without a form.
        var review = Files().CleanHtml(Guid.NewGuid(), 3, """<form action="https://example.org/x"><p>Is <select disabled="disabled"><option selected="selected">four</option></select></p></form>""",
            keepControls: true);
        Assert.Equal("""<p>Is <select disabled="disabled"><option selected="selected">four</option></select></p>""", review);
    }

    [Fact]
    public void Html_is_cleaned_and_its_files_point_at_the_proxy()
    {
        var html = Files().CleanHtml(Guid.NewGuid(), 3, $"""<p onclick="steal()">Office hours<script>alert(1)</script> <img src="{LabFixtures.Site}/pluginfile.php/69/mod_label/intro/logo.svg" alt="logo"></p><a href="javascript:alert(1)">x</a><a href="https://example.org/a">ok</a><iframe src="https://example.org"></iframe>""");

        Assert.DoesNotContain("script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("iframe", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pluginfile", html, StringComparison.Ordinal);
        Assert.Matches("""<img src="/me/campus-virtual/files/[0-9a-f-]{36}" alt="logo">""", html);
        Assert.Contains("""<a href="https://example.org/a">ok</a>""", html, StringComparison.Ordinal);
    }

    private static (CampusVirtualContents Contents, CourseContents Builder) Build(string label, long courseId,
        Dictionary<long, CampusVirtualPart>? retags = null)
    {
        var builder = new CourseContents(Guid.NewGuid(), courseId, LabFixtures.Site, Files(), retags ?? [], new Dictionary<long, CampusVirtualItemSeen>(),
            null, DateTimeOffset.UtcNow);
        return (builder.Build(LabFixtures.Element("core_course_get_contents", label)), builder);
    }

    private static CampusVirtualItem Item(CampusVirtualContents contents, long cmid) => CourseContents.Leaves(contents.Sections).Single(i => i.Cmid == cmid);

    [Fact]
    public void A_course_with_lecture_and_lab_sections_is_grouped_by_part()
    {
        var (c1, _) = Build("c1", 3);

        Assert.Equal(CampusVirtualContentsMode.Parts, c1.Mode);
        Assert.Equal([CampusVirtualPart.Info, CampusVirtualPart.Course, CampusVirtualPart.Lab],
            c1.Parts.Select(p => p.Part).Where(p => p is CampusVirtualPart.Info or CampusVirtualPart.Course or CampusVirtualPart.Lab));
        Assert.True(c1.Parts.Single(p => p.Part == CampusVirtualPart.Other).Count > 0); // never hidden, always counted
        Assert.Equal((CampusVirtualPart.Info, CampusVirtualPartSource.Section), (c1.Sections[0].Part, c1.Sections[0].PartSource));
        Assert.Equal((CampusVirtualPart.Course, CampusVirtualPartSource.Section), (Item(c1, 48).Part, Item(c1, 48).PartSource));
        // "Lab handbook" sits in "Useful Information", which names no part: its own name puts it in Lab.
        Assert.Equal((CampusVirtualPart.Lab, CampusVirtualPartSource.Item, (string?)null), (Item(c1, 47).Part, Item(c1, 47).PartSource, Item(c1, 47).MovedFrom));
        // Nothing classifies "Course rules": Other, never hidden.
        Assert.Equal((CampusVirtualPart.Other, CampusVirtualPartSource.None), (Item(c1, 43).Part, Item(c1, 43).PartSource));

        var pdf = Assert.Single(Item(c1, 48).Files);
        Assert.Equal(("Lecture 1 - Introduction.pdf", "application/pdf", (long?)3512), (pdf.Name, pdf.MimeType, pdf.Size));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796654359), pdf.ModifiedAt);
        Assert.Equal("Curs 2 - Arhitecturi ăîșțâ.pdf", Assert.Single(Item(c1, 49).Files).Name);

        var restricted = Item(c1, 75);
        Assert.False(restricted.Available);
        Assert.StartsWith("Disponibil de la 21 December 2026", restricted.Restriction, StringComparison.Ordinal);
        Assert.Contains("/me/campus-virtual/files/", Item(c1, 46).Html, StringComparison.Ordinal);
        Assert.Equal($"{LabFixtures.Site}/mod/resource/view.php?id=48", Item(c1, 48).CvUrl);
        Assert.Equal(("https://example.org/syllabus", "example.org"), (Item(c1, 44).Link!.Url, Item(c1, 44).Link!.Domain));
    }

    [Fact]
    public void Romanian_section_names_group_too()
    {
        var (c4, _) = Build("c4", 6);
        Assert.Equal(CampusVirtualContentsMode.Parts, c4.Mode);
        Assert.Equal(["General", "Curs", "Laborator", "Seminar", "Evaluare"], c4.Sections.Select(s => s.Name)); // the empty section is dropped
        Assert.Equal([CampusVirtualPart.Info, CampusVirtualPart.Course, CampusVirtualPart.Lab, CampusVirtualPart.Seminar, CampusVirtualPart.Exam],
            c4.Sections.Select(s => s.Part!.Value));
    }

    [Fact]
    public void A_weekly_course_keeps_its_weeks_with_subsections_nested_and_kind_chips()
    {
        var (c3, _) = Build("c3", 5);

        Assert.Equal(CampusVirtualContentsMode.Weeks, c3.Mode);
        Assert.Empty(c3.Parts);
        Assert.DoesNotContain(c3.Sections, s => s.Id is 37 or 38 or 39 or 40); // delegated sections live inside their week
        var week1 = c3.Sections.Single(s => s.Name == "1 March - 7 March");
        Assert.Equal(["Course", "Lab"], week1.Items.Select(i => i.Subsection!.Name));
        var lab = week1.Items[1].Subsection!;
        Assert.Equal([128L, 131L, 132L], lab.Items.Select(i => i.Cmid));
        Assert.All(lab.Items, i => Assert.Equal(CampusVirtualPart.Lab, i.KindChip)); // from the subsection's name when theirs says nothing
        Assert.DoesNotContain(c3.Sections, s => s.Name == "15 March - 21 March"); // empty weeks are dropped
    }

    /// <summary>Course c4's sections by name are Curs, Laborator, Seminar and Evaluare. Moving the only lecture section, or every one,
    /// keeps the course grouped (#191): otherwise the student's parts can't be read back or undone.</summary>
    [Fact]
    public void Moving_sections_never_switches_the_grouping_off()
    {
        var ids = Build("c4", 6).Contents.Sections.ToDictionary(s => s.Name, s => s.Id);
        foreach (var moved in new Dictionary<long, CampusVirtualPart>[]
        {
            new() { [ids["Curs"]] = CampusVirtualPart.Project, [ids["Evaluare"]] = CampusVirtualPart.Course },
            new() { [ids["Curs"]] = CampusVirtualPart.Project },
            new() { [ids["Curs"]] = CampusVirtualPart.Other, [ids["Laborator"]] = CampusVirtualPart.Other, [ids["Seminar"]] = CampusVirtualPart.Exam },
        })
        {
            var (c4, _) = Build("c4", 6, moved);
            Assert.Equal(CampusVirtualContentsMode.Parts, c4.Mode);
            Assert.Equal(moved, c4.Sections.Where(s => s.Retagged).ToDictionary(s => s.Id, s => s.Part!.Value)); // what an app sends back
        }
    }

    [Fact]
    public void The_students_retag_wins_and_can_switch_a_course_to_parts()
    {
        var (c1, _) = Build("c1", 3, new() { [8] = CampusVirtualPart.Seminar });
        var useful = c1.Sections.Single(s => s.Id == 8);
        Assert.Equal((CampusVirtualPart.Seminar, CampusVirtualPartSource.Student, true), (useful.Part, useful.PartSource, useful.Retagged));
        Assert.All(useful.Items, i => Assert.Equal((CampusVirtualPart.Seminar, CampusVirtualPartSource.Student), (i.Part!.Value, i.PartSource!.Value)));

        var (c3, _) = Build("c3", 5, new() { [24] = CampusVirtualPart.Course, [25] = CampusVirtualPart.Lab });
        Assert.Equal(CampusVirtualContentsMode.Parts, c3.Mode);
    }

    private static JsonElement Table(string rowId, string? content) => JsonSerializer.SerializeToElement(new
    {
        tables = new[] { new { tabledata = new object[] { new { leader = new { rowspan = 2 } }, new { itemname = new { id = rowId, content } } } } },
    });

    /// <summary>The names as Moodle's grade table has them (recorded on the lab, 5.2.3: a category in the course's own, one in that
    /// one): text, by category.</summary>
    [Fact]
    public void Category_names_come_from_the_grade_table()
    {
        var names = Grades.CategoryNames(LabFixtures.Element("gradereport_user_get_grades_table"));
        Assert.Equal([(7, "API speed course 5"), (8, "Laborator & teme"), (9, "Teste")], names.OrderBy(n => n.Key).Select(n => (n.Key, n.Value)));
    }

    /// <summary>The table is HTML made for people. A row that isn't as known gives no name, never a wrong one, and a name is only
    /// ever text.</summary>
    [Theory]
    [InlineData("cat_8_14", """<div><a data-categoryid=8 href="#"><span>Derulează</span></a> <span>Teme</span></div>""", "Teme")]
    [InlineData("cat_8_14", """<div><a data-categoryid=8></a><span> <b onclick="x()">Teme</b> &lt;i&gt; </span></div>""", "Teme <i>")]
    [InlineData("cat_8_14", """<div><a data-categoryid=9></a><span>Teme</span></div>""", null)] // two ids
    [InlineData("row_8_14", """<div><a data-categoryid=8></a><span>Teme</span></div>""", null)] // not a category's row
    [InlineData("cat_8_14", """<div><a data-categoryid=8></a><span>Teme</span><span>Total</span></div>""", null)] // which one?
    [InlineData("cat_8_14", """<div><a data-categoryid=8></a><a data-categoryid=8></a><span>Teme</span></div>""", null)]
    [InlineData("cat_8_14", """<div><a data-categoryid=8><span>Derulează</span></a>Teme</div>""", null)] // the button's text isn't the name
    [InlineData("cat_8_14", """<div><a data-categoryid=8></a><span> </span></div>""", null)]
    [InlineData("cat_8_14", "<h1>Teme</h1>", null)]
    [InlineData("cat_8_14", "", null)]
    [InlineData("cat_8_14", null, null)]
    [InlineData("cat_99999999999999999999_14", """<div><a data-categoryid=99999999999999999999></a><span>Teme</span></div>""", null)]
    public void A_row_of_the_grade_table_gives_its_name_or_none(string rowId, string? content, string? name) =>
        Assert.Equal(name, Grades.CategoryNames(Table(rowId, content)).Values.SingleOrDefault());

    [Fact]
    public void Two_names_for_one_category_are_none_and_so_is_a_table_that_isnt_one()
    {
        var table = LabFixtures.Response("gradereport_user_get_grades_table");
        var rows = table["tables"]![0]!["tabledata"]!.AsArray();
        var again = rows.Single(r => (string?)r!["itemname"]?["id"] == "cat_8_14")!.DeepClone();
        rows.Add(again.DeepClone()); // the same row twice says the same
        Assert.Equal("Laborator & teme", Grades.CategoryNames(JsonSerializer.SerializeToElement(table))[8]);
        again["itemname"]!["content"] = ((string)again["itemname"]!["content"]!).Replace("Laborator", "Curs", StringComparison.Ordinal);
        rows.Add(again);
        Assert.Equal([7, 9], Grades.CategoryNames(JsonSerializer.SerializeToElement(table)).Keys.Order());

        foreach (var other in new[] { "[]", "null", "\"x\"", "{}", """{ "tables": [ [] ] }""", """{ "tables": [ { "tabledata": [ [], null, 1, { "itemname": [] } ] } ] }""" })
        {
            Assert.Empty(Grades.CategoryNames(JsonDocument.Parse(other).RootElement));
        }
    }

    /// <summary>Where the names aren't asked for, they would have changed nothing.</summary>
    [Theory]
    [InlineData(7L, false)] // the course's own category
    [InlineData(null, false)] // none said: the course's own
    [InlineData(8L, true)]
    public void Category_names_matter_only_below_the_courses_own_category(long? category, bool shown)
    {
        var item = $$"""{ "id": 134, "itemname": "Tema 1", "itemtype": "manual", "categoryid": {{category?.ToString(CultureInfo.InvariantCulture) ?? "null"}}, "graderaw": 8, "grademin": 0, "grademax": 10 }""";
        using var report = JsonDocument.Parse($$"""{ "usergrades": [ { "gradeitems": [ {{item}}, { "id": 130, "itemtype": "course", "iteminstance": 7, "graderaw": 8 } ] } ] }""");
        string Json(Dictionary<long, string> names) => JsonSerializer.Serialize(
            Grades.Build(Guid.Empty, 3, report.RootElement, names, Files(), null, null, DateTimeOffset.UnixEpoch).Grades);

        Assert.Equal(shown, Grades.ShowsCategoryNames(report.RootElement));
        Assert.Equal(shown, Json([]) != Json(new() { [8] = "Laborator" }));
    }

    [Fact]
    public void Grades_come_as_numbers_by_category_with_the_course_total_apart()
    {
        var names = new Dictionary<long, string> { [2] = "Distributed systems and algorithms" };
        var (grades, seen) = Grades.Build(Guid.NewGuid(), 3, LabFixtures.Element("gradereport_user_get_grade_items", "c1"), names, Files(), null, null,
            DateTimeOffset.UtcNow);

        var category = Assert.Single(grades.Categories);
        Assert.Null(category.Name); // the course's own category
        var homework = category.Items.Single(i => i.Cmid == 85);
        Assert.Equal((8.5, 0d, 10d, (double?)85), (homework.Value.Grade!.Value, homework.Value.Min, homework.Value.Max, homework.Value.Percentage));
        Assert.Equal("<p>Good work. See the <strong>annotated file</strong> for details.</p>", homework.FeedbackHtml);
        Assert.Equal(("manual", (long?)null, 9d), (category.Items.Single(i => i.Name == "Lab activity (manual grade)").Kind,
            category.Items.Single(i => i.Name == "Lab activity (manual grade)").Cmid, category.Items.Single(i => i.Name == "Lab activity (manual grade)").Value.Grade!.Value));
        Assert.Null(category.Items.Single(i => i.Cmid == 80).Value.Grade);
        Assert.Equal(32d, grades.CourseTotal!.Max);
        Assert.DoesNotContain(category.Items, i => i.IsNew);
        Assert.Equal(category.Items.Count, seen.Count);
    }
}

/// <summary>Courses through the API (CampusPulse-ro/api#86) against the lab's recorded answers.</summary>
public sealed class CampusVirtualCourseApiTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private const string PdfPath = "/webservice/pluginfile.php/71/mod_resource/content/0/Lecture%201%20-%20Introduction.pdf?forcedownload=1";

    private static readonly byte[] Pdf = [.. Encoding.ASCII.GetBytes("%PDF-1.4\n"), .. Enumerable.Range(0, 3503).Select(i => (byte)(i % 251))];

    private sealed class LabApp : IDisposable
    {
        public LabApp(PostgresAppFactory factory, CollectingLoggerProvider? logs = null, Dictionary<string, string>? settings = null)
        {
            // With a log collector, everything down to Trace: a URL with the token would show there.
            settings ??= [];
            if (logs is not null)
            {
                settings["Logging:LogLevel:Default"] = "Trace";
            }

            App = new CampusVirtualApp(factory, settings: settings, logs: logs, baseUrl: LabFixtures.Site);
            Contents = LabFixtures.ContentsLabels.ToDictionary(c => c.Key, c => LabFixtures.Response("core_course_get_contents", c.Value));
            LabFixtures.Use(App.Moodle, Contents);
            App.Moodle.FileBytes[PdfPath] = (Pdf, "application/pdf");
        }

        public CampusVirtualApp App { get; }

        public Dictionary<long, JsonNode> Contents { get; }

        public void Dispose() => App.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [PostgresFact]
    public async Task The_list_groups_courses_by_the_students_year_and_semester()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var list = await lab.App.Read<CampusVirtualCourseList>(await lab.App.Get(student, "/me/campus-virtual/courses"));

        // C1 and C2 are semester-1 courses of year 4, C3 semester 2; C5 is year 3, C4 year 1; CPTEST has no year.
        var (startYear, semester) = CourseNames.Term(Timetable.RomanianTime.DateOf(lab.App.Accounts.Clock.GetUtcNow()));
        Assert.Equal((CourseNames.AcademicYear(startYear), semester, (int?)4), (list.AcademicYear, list.Semester, list.StudentYear));
        string[] own = semester == 1 ? ["YourYear 4 Current 3,4", "YourYear 4 Upcoming 5"] : ["YourYear 4 Current 5", "YourYear 4 Earlier 3,4"];
        Assert.Equal([.. own, "OtherYear 3  7", "OtherYear 1  6", "Faculty   2"],
            list.Groups.Select(g => $"{g.Kind} {g.Year} {g.SemesterState} {string.Join(',', g.Courses.Select(c => c.Id).Order())}"));
        var stq = list.Groups.SelectMany(g => g.Courses).Single(c => c.Id == 4);
        Assert.True(stq.Code.Elective);
        Assert.Equal(["Teodora Testescu"], stq.Staff);
        Assert.Equal($"{LabFixtures.Site}/course/view.php?id=4", stq.CvUrl);
        Assert.Equal(36.8, list.Groups.SelectMany(g => g.Courses).Single(c => c.Id == 3).Progress);

        await using var db = factory.CreateDbContext();
        Assert.Equal(6, await db.CampusVirtualCourses.CountAsync(c => c.UserId == student.Id));
    }

    private static async Task<CampusVirtualFileRef> LecturePdf(LabApp lab, CampusVirtualApp.Student student)
    {
        var contents = await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        return CourseContents.Leaves(contents.Sections).Single(i => i.Cmid == 48).Files.Single();
    }

    [PostgresFact]
    public async Task A_file_link_works_without_a_bearer_with_ranges_until_it_expires()
    {
        var logs = new CollectingLoggerProvider();
        using var lab = new LabApp(factory, logs);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var pdf = await LecturePdf(lab, student);

        var link = await lab.App.Read<CampusVirtualFileLink>(
            await lab.App.Accounts.Post($"/me/campus-virtual/files/{pdf.FileId}/link", new { }, student.AccessToken));

        Assert.Equal(pdf.FileId, link.FileId);
        Assert.StartsWith($"/campus-virtual/files/{pdf.FileId}?user={student.Id:D}&exp=", link.Url, StringComparison.Ordinal);
        Assert.Equal(lab.App.Accounts.Clock.GetUtcNow().ToUnixTimeSeconds() + 600, link.ExpiresAt.ToUnixTimeSeconds());
        var client = lab.App.Accounts.Client;
        var whole = await client.GetAsync(link.Url);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(Pdf, await whole.Content.ReadAsByteArrayAsync());
        Assert.Equal(("application/pdf", "inline"), (whole.Content.Headers.ContentType?.MediaType, whole.Content.Headers.ContentDisposition?.DispositionType));
        Assert.True(whole.Headers.CacheControl is { Private: true, NoStore: true }, $"{whole.Headers.CacheControl}");

        // Seeking, as a <video> or pdf.js does; a download link; a client that kept a copy asking with the ETag.
        var part = new HttpRequestMessage(HttpMethod.Get, link.Url + "&download=true");
        part.Headers.Range = new RangeHeaderValue(100, 199);
        var partial = await client.SendAsync(part);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal(Pdf[100..200], await partial.Content.ReadAsByteArrayAsync());
        Assert.Equal("attachment", partial.Content.Headers.ContentDisposition?.DispositionType);
        var again = new HttpRequestMessage(HttpMethod.Get, link.Url);
        again.Headers.TryAddWithoutValidation("If-None-Match", whole.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.NotModified, (await client.SendAsync(again)).StatusCode);

        // Past its expiry: 403, and nothing is asked of Campus Virtual. A new link works again.
        var fetches = lab.App.Moodle.CallsOf("webservice_pluginfile").Count();
        lab.App.Accounts.Clock.Advance(TimeSpan.FromMinutes(10));
        var (status, type, _) = await CampusVirtualApp.ProblemOf(await client.GetAsync(link.Url));
        Assert.Equal((HttpStatusCode.Forbidden, "campus-virtual-link-expired"), (status, type));
        Assert.Equal(fetches, lab.App.Moodle.CallsOf("webservice_pluginfile").Count());
        var fresh = await lab.App.Read<CampusVirtualFileLink>(
            await lab.App.Accounts.Post($"/me/campus-virtual/files/{pdf.FileId}/link", new { }, student.AccessToken));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(fresh.Url)).StatusCode);

        // The student's token went to Campus Virtual; the link's signature is in no log line (the request log has no query).
        Assert.All(lab.App.Moodle.CallsOf("webservice_pluginfile"), c => Assert.Equal(student.MoodleToken, c.Token));
        var sig = link.Url[(link.Url.IndexOf("sig=", StringComparison.Ordinal) + 4)..];
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(sig, StringComparison.Ordinal)
            || e.Message.Contains(student.MoodleToken, StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task A_file_link_is_only_made_for_the_students_own_file_and_an_altered_one_is_refused()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var other = await lab.App.ConnectedStudent(moodleUserId: 3);
        var pdf = await LecturePdf(lab, student);
        var otherPdf = await LecturePdf(lab, other); // the same file on Campus Virtual, the other student's own id
        Assert.NotEqual(pdf.FileId, otherPdf.FileId);
        var accounts = lab.App.Accounts;

        // Another student can't have a link made to this student's file id, one at a time or in a batch.
        Assert.Equal(HttpStatusCode.NotFound, (await accounts.Post($"/me/campus-virtual/files/{pdf.FileId}/link", new { }, other.AccessToken)).StatusCode);
        var batch = await lab.App.Read<CampusVirtualFileLinkList>(await accounts.Post("/me/campus-virtual/files/links",
            new { fileIds = new[] { pdf.FileId, otherPdf.FileId, Guid.NewGuid(), otherPdf.FileId } }, other.AccessToken));
        Assert.Equal([otherPdf.FileId], batch.Links.Select(l => l.FileId));
        Assert.Equal(HttpStatusCode.OK, (await accounts.Client.GetAsync(batch.Links.Single().Url)).StatusCode);
        foreach (var count in new[] { 0, CampusVirtualFileLinks.MaxBatch + 1 })
        {
            var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            Assert.Equal(HttpStatusCode.BadRequest, (await accounts.Post("/me/campus-virtual/files/links", new { fileIds = ids }, other.AccessToken)).StatusCode);
        }

        // Altered links are 404 (never "expired"), and nothing is asked of Campus Virtual.
        var link = await lab.App.Read<CampusVirtualFileLink>(
            await accounts.Post($"/me/campus-virtual/files/{pdf.FileId}/link", new { }, student.AccessToken));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("https://api.test" + link.Url).Query);
        var (exp, sig, user) = (long.Parse(query["exp"]!, System.Globalization.CultureInfo.InvariantCulture), query["sig"].ToString(), student.Id);
        var fetches = lab.App.Moodle.CallsOf("webservice_pluginfile").Count();
        foreach (var altered in new[]
                 {
                     $"/campus-virtual/files/{pdf.FileId}?user={user}&exp={exp}&sig={(sig[0] == 'A' ? 'B' : 'A')}{sig[1..]}",
                     $"/campus-virtual/files/{pdf.FileId}?user={user}&exp={exp + 3600}&sig={sig}",
                     $"/campus-virtual/files/{otherPdf.FileId}?user={user}&exp={exp}&sig={sig}",
                     $"/campus-virtual/files/{pdf.FileId}?user={other.Id}&exp={exp}&sig={sig}",
                     $"/campus-virtual/files/{otherPdf.FileId}?user={other.Id}&exp={exp}&sig={sig}",
                     $"/campus-virtual/files/{Guid.NewGuid()}?user={user}&exp={exp}&sig={sig}",
                     $"/campus-virtual/files/{pdf.FileId}?exp={exp}&sig={sig}",
                     $"/campus-virtual/files/{pdf.FileId}?user=someone&exp={exp}&sig={sig}",
                     $"/campus-virtual/files/{pdf.FileId}?user={user}&exp={exp}",
                     $"/campus-virtual/files/{pdf.FileId}?user={user}&exp=soon&sig={sig}",
                     $"/campus-virtual/files/{pdf.FileId}",
                 })
        {
            Assert.True((await accounts.Client.GetAsync(altered)).StatusCode == HttpStatusCode.NotFound, altered);
        }

        Assert.Equal(fetches, lab.App.Moodle.CallsOf("webservice_pluginfile").Count());
        Assert.Equal(HttpStatusCode.OK, (await accounts.Client.GetAsync(link.Url)).StatusCode);
    }

    /// <summary>A class behind one campus address: each student's links take from their own files bucket (shared with
    /// their bearer requests), and links whose signature fails only from the address's Anonymous bucket.</summary>
    [PostgresFact]
    public async Task File_links_are_counted_per_student_not_per_address()
    {
        using var lab = new LabApp(factory, settings: new Dictionary<string, string>
        {
            ["RateLimits:CampusVirtualFiles:Burst"] = "3",
            ["RateLimits:CampusVirtualFiles:PerMinute"] = "1",
            ["RateLimits:Anonymous:Burst"] = "6",
            ["RateLimits:Anonymous:PerMinute"] = "1",
        });
        var accounts = lab.App.Accounts;
        var students = new List<(CampusVirtualApp.Student Student, CampusVirtualFileRef Pdf)>();
        for (var i = 0; i < 3; i++)
        {
            var student = await lab.App.ConnectedStudent(moodleUserId: 3);
            students.Add((student, await LecturePdf(lab, student)));
        }

        async Task<string> LinkOf(int i) => (await lab.App.Read<CampusVirtualFileLink>(await accounts.Post(
            $"/me/campus-virtual/files/{students[i].Pdf.FileId}/link", new { }, students[i].Student.AccessToken))).Url;

        // The first student uses up their bucket (a link, two reads), by link and by bearer alike.
        var first = await LinkOf(0);
        Assert.Equal(HttpStatusCode.OK, (await accounts.Client.GetAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await accounts.Client.GetAsync(first)).StatusCode);
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate-limited"), await AccountsApp.Problem(await accounts.Client.GetAsync(first)));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await lab.App.Get(students[0].Student, $"/me/campus-virtual/files/{students[0].Pdf.FileId}")).StatusCode);

        // The second, from the same address, isn't touched.
        var second = await LinkOf(1);
        Assert.Equal(HttpStatusCode.OK, (await accounts.Client.GetAsync(second)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await accounts.Client.GetAsync(second)).StatusCode);

        // Links whose signature fails: the address's Anonymous bucket holds them (6 here, some already taken by the
        // students' sign-ins, which are anonymous too).
        var forged = $"/campus-virtual/files/{students[2].Pdf.FileId}?user={students[2].Student.Id}&exp=4102444800&sig={new string('A', 43)}";
        var statuses = new List<HttpStatusCode>();
        while (statuses.Count < 7 && statuses.LastOrDefault() != HttpStatusCode.TooManyRequests)
        {
            statuses.Add((await accounts.Client.GetAsync(forged)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.All(statuses[..^1], status => Assert.Equal(HttpStatusCode.NotFound, status));

        // Signed links from that address still work: they never count against it.
        Assert.Equal(HttpStatusCode.OK, (await accounts.Client.GetAsync(await LinkOf(2))).StatusCode);
    }

    [PostgresFact]
    public async Task A_course_comes_with_its_staff_and_whether_they_can_be_messaged()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var course = await lab.App.Read<CampusVirtualCourseDetail>(await lab.App.Get(student, "/me/campus-virtual/courses/3"));

        Assert.Equal(("S1-L-AC-CTIEN4-DSA", "Distributed systems and algorithms", (int?)4), (course.ShortName, course.FullName, course.Code.Year));
        var teacher = Assert.Single(course.Staff);
        Assert.Equal(("Teodora Testescu", true, false, (bool?)false), (teacher.FullName, teacher.CanMessage, teacher.RequiresContact, teacher.Online));
        Assert.Empty(teacher.Roles); // no timetable for this student: no guessed role
        Assert.NotNull(teacher.Photo); // a Campus Virtual picture, through the proxy
        Assert.Equal((HttpStatusCode.NotFound, "https://tools.ietf.org/html/rfc9110#section-15.5.5"),
            await AccountsApp.Problem(await lab.App.Get(student, "/me/campus-virtual/courses/999")));
    }

    [PostgresFact]
    public async Task Files_are_served_to_the_student_whose_contents_listed_them_with_ranges_and_never_a_logged_token()
    {
        var logs = new CollectingLoggerProvider();
        using var lab = new LabApp(factory, logs);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var other = await lab.App.ConnectedStudent(moodleUserId: 3);

        var contents = await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        var pdf = CourseContents.Leaves(contents.Sections).Single(i => i.Cmid == 48).Files.Single();

        var whole = await lab.App.Get(student, $"/me/campus-virtual/files/{pdf.FileId}");
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(Pdf, await whole.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/pdf", whole.Content.Headers.ContentType?.MediaType);
        Assert.Equal(("inline", "Lecture 1 - Introduction.pdf"), (whole.Content.Headers.ContentDisposition?.DispositionType,
            whole.Content.Headers.ContentDisposition?.FileNameStar));
        var etag = whole.Headers.ETag!.Tag;
        Assert.True(whole.Headers.CacheControl is { Private: true, NoStore: true }, $"{whole.Headers.CacheControl}");

        var request = new HttpRequestMessage(HttpMethod.Get, $"/me/campus-virtual/files/{pdf.FileId}?download=true");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
        request.Headers.Range = new RangeHeaderValue(0, 99);
        var part = await lab.App.Accounts.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(Pdf[..100], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal("bytes 0-99/3512", part.Content.Headers.ContentRange?.ToString());
        Assert.Equal("attachment", part.Content.Headers.ContentDisposition?.DispositionType);

        var again = new HttpRequestMessage(HttpMethod.Get, $"/me/campus-virtual/files/{pdf.FileId}");
        again.Headers.Authorization = new AuthenticationHeaderValue("Bearer", student.AccessToken);
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await lab.App.Accounts.Client.SendAsync(again)).StatusCode);

        // Another student never got that id: 404, and nothing is asked of Campus Virtual.
        var fetches = lab.App.Moodle.CallsOf("webservice_pluginfile").Count();
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(other, $"/me/campus-virtual/files/{pdf.FileId}")).StatusCode);
        Assert.Equal(fetches, lab.App.Moodle.CallsOf("webservice_pluginfile").Count());

        // The token went to Campus Virtual in the query, as Moodle wants, and into no log line at any level.
        Assert.All(lab.App.Moodle.CallsOf("webservice_pluginfile"), c => Assert.Equal(student.MoodleToken, c.Token));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("token=", StringComparison.Ordinal)
            || e.Message.Contains(student.MoodleToken, StringComparison.Ordinal) || e.Message.Contains("pluginfile.php", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.Message.Contains("webservice_pluginfile for", StringComparison.Ordinal));
    }

    /// <summary>A link opens without signing in, so also by itself in a tab: a web page or an SVG that someone uploaded is no page there
    /// (api#240).</summary>
    [PostgresTheory]
    [InlineData("text/html", "text/plain", "inline")]
    [InlineData("image/svg+xml", "image/svg+xml", "attachment")]
    [InlineData("application/pdf", "application/pdf", "inline")]
    public async Task A_file_opened_by_itself_is_never_a_page_of_the_api(string given, string type, string disposition)
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var file = await LecturePdf(lab, student);
        var bytes = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");
        lab.App.Moodle.FileBytes[PdfPath] = (bytes, given);
        var link = await lab.App.Read<CampusVirtualFileLink>(
            await lab.App.Accounts.Post($"/me/campus-virtual/files/{file.FileId}/link", new { }, student.AccessToken));

        foreach (var answer in new[] { await lab.App.Accounts.Client.GetAsync(link.Url), await lab.App.Get(student, $"/me/campus-virtual/files/{file.FileId}") })
        {
            Assert.Equal((type, disposition), (answer.Content.Headers.ContentType?.MediaType, answer.Content.Headers.ContentDisposition?.DispositionType));
            Assert.Equal(bytes, await answer.Content.ReadAsByteArrayAsync());
            Assert.Equal("nosniff", answer.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal(given == "application/pdf" ? "default-src 'none'; frame-ancestors 'none'" // a browser's own viewer doesn't open one in a sandbox
                : "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; sandbox", answer.Headers.GetValues("Content-Security-Policy").Single());
        }

        var download = await lab.App.Accounts.Client.GetAsync(link.Url + "&download=true");
        Assert.Equal((given, "attachment"), (download.Content.Headers.ContentType?.MediaType, download.Content.Headers.ContentDisposition?.DispositionType));
    }

    [PostgresFact]
    public async Task A_courses_own_json_file_is_served_and_moodles_json_errors_stay_errors()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        const string path = "/webservice/pluginfile.php/96/mod_resource/content/0/config.json?forcedownload=1";
        var json = Encoding.UTF8.GetBytes("{\n  \"lab\": 3,\n  \"board\": \"virtual\",\n  \"errorcode\": \"none\"\n}\n");
        lab.App.Moodle.FileBytes[path] = (json, "application/json");
        var contents = await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        var config = CourseContents.Leaves(contents.Sections).Single(i => i.Cmid == 73).Files.Single(); // the lab's DSA config.json

        // A file comes with a Content-Disposition, JSON or not (even one naming an "errorcode" of its own).
        var file = await lab.App.Get(student, $"/me/campus-virtual/files/{config.FileId}");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(json, await file.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/json", file.Content.Headers.ContentType?.MediaType);

        // Moodle's own error as cv.upt.ro sends it: HTTP 200, JSON, no Content-Disposition.
        lab.App.Moodle.Override = call => call.Function == "webservice_pluginfile"
            ? FakeMoodle.Json(new { error = "Nu aveți permisiunea", errorcode = "nopermissions", stacktrace = (string?)null, debuginfo = (string?)null })
            : null;
        var (status, type, body) = await CampusVirtualApp.ProblemOf(await lab.App.Get(student, $"/me/campus-virtual/files/{config.FileId}"));
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-error", "nopermissions"), (status, type, body.GetProperty("moodleError").GetString()));

        // An answer that names no file isn't the file, whatever it is.
        lab.App.Moodle.Override = call => call.Function == "webservice_pluginfile"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<h1>Back soon</h1>", Encoding.UTF8, "text/html") }
            : null;
        Assert.Equal((HttpStatusCode.BadGateway, "campus-virtual-unavailable"),
            await AccountsApp.Problem(await lab.App.Get(student, $"/me/campus-virtual/files/{config.FileId}")));

        // A file gone from Campus Virtual: Moodle's 404 with its JSON error.
        lab.App.Moodle.Override = null;
        lab.App.Moodle.FileBytes.Remove(path);
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, $"/me/campus-virtual/files/{config.FileId}")).StatusCode);
    }

    [PostgresFact]
    public async Task A_course_Campus_Virtual_stops_giving_becomes_history_until_the_student_deletes_it()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        await lab.App.Read<CampusVirtualCourseList>(await lab.App.Get(student, "/me/campus-virtual/courses"));

        var (status, type, body) = await CampusVirtualApp.ProblemOf(await lab.App.Get(student, "/me/campus-virtual/courses/9/contents"));
        Assert.Equal((HttpStatusCode.Gone, "campus-virtual-no-access", false), (status, type, body.GetProperty("historyAvailable").GetBoolean()));

        await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        await lab.App.Read<CampusVirtualGrades>(await lab.App.Get(student, "/me/campus-virtual/courses/3/grades"));
        lab.Contents.Remove(3); // UPT unenrolled the student
        (status, type, body) = await CampusVirtualApp.ProblemOf(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        Assert.Equal((HttpStatusCode.Gone, "campus-virtual-no-access", true), (status, type, body.GetProperty("historyAvailable").GetBoolean()));

        var history = await lab.App.Read<CampusVirtualHistory>(await lab.App.Get(student, "/me/campus-virtual/history"));
        var kept = Assert.Single(Assert.Single(history.Years).Courses);
        Assert.Equal((3L, "2026-2027"), (kept.Id, history.Years[0].AcademicYear));
        var detail = await lab.App.Read<CampusVirtualKeptCourseDetail>(await lab.App.Get(student, "/me/campus-virtual/history/3"));
        Assert.Contains(CourseContents.Leaves(detail.Contents!.Sections), i => i.Cmid == 48);
        Assert.Contains(detail.Grades!.Categories.SelectMany(c => c.Items), i => i.Cmid == 85);

        Assert.Equal(HttpStatusCode.NoContent, (await lab.App.Accounts.Send(HttpMethod.Delete, "/me/campus-virtual/history/3", bearer: student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/history/3")).StatusCode);
        await using var db = factory.CreateDbContext();
        Assert.False(await db.CampusVirtualFiles.AnyAsync(f => f.UserId == student.Id && f.CourseId == 3));
    }

    [PostgresFact]
    public async Task What_changed_since_the_last_visit_is_new()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var first = await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        Assert.DoesNotContain(CourseContents.Leaves(first.Sections), i => i.IsNew); // a first look marks nothing
        Assert.Equal(HttpStatusCode.NoContent, (await lab.App.Accounts.Send(HttpMethod.Post, "/me/campus-virtual/courses/3/visits", bearer: student.AccessToken)).StatusCode);
        lab.App.Accounts.Clock.Advance(TimeSpan.FromHours(2));

        // The teacher renames an item.
        var renamed = lab.Contents[3].AsArray().SelectMany(s => s!["modules"]!.AsArray()).Single(m => (long)m!["id"]! == 48)!;
        renamed["name"] = "Lecture 1 - Slides (PDF, updated)";
        var second = await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        Assert.Equal([48L], CourseContents.Leaves(second.Sections).Where(i => i.IsNew).Select(i => i.Cmid));
        Assert.True(second.Sections.Single(s => s.Items.Any(i => i.Cmid == 48)).IsNew);

        var list = await lab.App.Read<CampusVirtualCourseList>(await lab.App.Get(student, "/me/campus-virtual/courses"));
        Assert.Equal(1, list.Groups.SelectMany(g => g.Courses).Single(c => c.Id == 3).NewCount);
    }

    [PostgresFact]
    public async Task Grades_mark_what_was_graded_since_the_last_visit()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var answer = LabFixtures.Response("gradereport_user_get_grade_items", "c1");
        var recorded = lab.App.Moodle.Answers["gradereport_user_get_grade_items"];
        lab.App.Moodle.Answers["gradereport_user_get_grade_items"] = fields => fields["courseid"] == "3" ? answer.DeepClone() : recorded(fields);

        Assert.DoesNotContain((await lab.App.Read<CampusVirtualGrades>(await lab.App.Get(student, "/me/campus-virtual/courses/3/grades")))
            .Categories.SelectMany(c => c.Items), i => i.IsNew);
        await lab.App.Accounts.Send(HttpMethod.Post, "/me/campus-virtual/courses/3/visits", bearer: student.AccessToken);
        lab.App.Accounts.Clock.Advance(TimeSpan.FromHours(1));
        var homework2 = answer["usergrades"]![0]!["gradeitems"]!.AsArray().Single(i => (long)i!["id"]! == 45)!;
        homework2["graderaw"] = 7.25;

        var grades = await lab.App.Read<CampusVirtualGrades>(await lab.App.Get(student, "/me/campus-virtual/courses/3/grades"));
        Assert.Equal([45L], grades.Categories.SelectMany(c => c.Items).Where(i => i.IsNew).Select(i => i.Id));

        var none = await lab.App.Read<CampusVirtualGrades>(await lab.App.Get(student, "/me/campus-virtual/courses/6/grades"));
        Assert.Equal((false, 0), (none.Available, none.Categories.Count));
    }

    /// <summary>The categories' names are asked for only when a heading shows one: a graded item in a category below the course's own
    /// (api#230). They come from the student's own grade table (api#232); without an answer there, the grades come all the same.</summary>
    [PostgresFact]
    public async Task Category_names_are_asked_for_only_where_a_heading_shows_one()
    {
        const string table = "gradereport_user_get_grades_table";
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        var answer = LabFixtures.Response("gradereport_user_get_grade_items", "categories");
        lab.App.Moodle.Answers["gradereport_user_get_grade_items"] = _ => answer.DeepClone();
        JsonNode Item(string name) => answer["usergrades"]![0]!["gradeitems"]!.AsArray().Single(i => (string?)i!["itemname"] == name)!;
        async Task<(IEnumerable<string?> Headings, int Asked)> Read()
        {
            var grades = await lab.App.Read<CampusVirtualGrades>(await lab.App.Get(student, "/me/campus-virtual/courses/3/grades"));
            Assert.Contains(grades.Categories.SelectMany(c => c.Items), i => i.Name == "Prezenta");
            return (grades.Categories.Select(c => c.Name).ToList(), lab.App.Moodle.CallsOf(table).Count());
        }

        var (headings, asked) = await Read();
        Assert.Equal(([null, "Teste", "Laborator & teme"], 1), (headings, asked), HeadingsAndAsked);
        Assert.Equal(("3", "3"), (lab.App.Moodle.CallsOf(table).Single().Fields["courseid"], lab.App.Moodle.CallsOf(table).Single().Fields["userid"])); // the student's own

        var names = lab.App.Moodle.Answers[table];
        lab.App.Moodle.Answers[table] = _ => new JsonObject { ["exception"] = "required_capability_exception", ["errorcode"] = "nopermissions", ["message"] = "Nu aveți permisiunea" };
        (headings, asked) = await Read();
        Assert.Equal(([null, null, null], 2), (headings, asked), HeadingsAndAsked);
        lab.App.Moodle.Answers[table] = names;

        Item("Test 1")["gradeishidden"] = true; // not shown, nor is its category
        (headings, asked) = await Read();
        Assert.Equal(([null, "Laborator & teme"], 3), (headings, asked), HeadingsAndAsked);

        Item("Tema 1")["categoryid"] = 7; // the course's own
        (headings, asked) = await Read();
        Assert.Equal(([null], 3), (headings, asked), HeadingsAndAsked);
    }

    private static bool HeadingsAndAsked((IEnumerable<string?> Headings, int Asked) a, (IEnumerable<string?> Headings, int Asked) b) =>
        a.Asked == b.Asked && a.Headings.SequenceEqual(b.Headings);

    [PostgresFact]
    public async Task An_activity_shows_what_its_kind_has()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var page = await lab.App.Read<CampusVirtualActivity>(await lab.App.Get(student, "/me/campus-virtual/activities/43"));
        Assert.Equal(("page", 3L, "Course rules"), (page.ModName, page.CourseId, page.Name));
        Assert.Contains("<em>mandatory</em>", page.PageHtml, StringComparison.Ordinal);
        Assert.Matches("""<img src="/me/campus-virtual/files/[0-9a-f-]{36}" """, page.PageHtml!);

        var resource = await lab.App.Read<CampusVirtualActivity>(await lab.App.Get(student, "/me/campus-virtual/activities/48"));
        Assert.Equal("Lecture 1 - Introduction.pdf", Assert.Single(resource.Files).Name);
        var file = await lab.App.Get(student, $"/me/campus-virtual/files/{resource.Files[0].FileId}");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode); // listed by the activity: the student may open it

        var restricted = await lab.App.Read<CampusVirtualActivity>(await lab.App.Get(student, "/me/campus-virtual/activities/75"));
        Assert.False(restricted.Available);
        Assert.Equal(HttpStatusCode.NotFound, (await lab.App.Get(student, "/me/campus-virtual/activities/99999")).StatusCode);
    }

    [PostgresFact]
    public async Task Search_finds_kept_names_without_diacritics()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);
        await lab.App.Read<CampusVirtualCourseList>(await lab.App.Get(student, "/me/campus-virtual/courses"));
        await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/6/contents"));

        var calls = lab.App.Moodle.Calls.Count;
        var found = await lab.App.Read<CampusVirtualSearchResults>(await lab.App.Get(student, "/me/campus-virtual/search?q=INTRODUCERE%20in"));
        Assert.Contains(found.Results, r => r.Kind == CampusVirtualSearchKind.Activity && r.Cmid == 140 && r.CourseId == 6);
        var files = await lab.App.Read<CampusVirtualSearchResults>(await lab.App.Get(student, "/me/campus-virtual/search?q=arhitecturi%20aist"));
        Assert.Contains(files.Results, r => r.Kind == CampusVirtualSearchKind.File && r.FileId is not null && r.Name == "Curs 2 - Arhitecturi ăîșțâ.pdf");
        var courses = await lab.App.Read<CampusVirtualSearchResults>(await lab.App.Get(student, "/me/campus-virtual/search?q=distrib"));
        Assert.Contains(courses.Results, r => r.Kind == CampusVirtualSearchKind.Course && r.CourseId == 3);
        Assert.Equal(calls, lab.App.Moodle.Calls.Count); // no call to Campus Virtual
        Assert.Equal(HttpStatusCode.BadRequest, (await lab.App.Get(student, "/me/campus-virtual/search?q=a")).StatusCode);
    }

    [PostgresFact]
    public async Task Retags_are_kept_for_the_student_and_change_the_grouping()
    {
        using var lab = new LabApp(factory);
        var student = await lab.App.ConnectedStudent(moodleUserId: 3);

        var saved = await lab.App.Read<CampusVirtualSectionParts>(await lab.App.Accounts.Send(HttpMethod.Put,
            "/me/campus-virtual/courses/3/section-parts", new { parts = new Dictionary<string, string> { ["8"] = "seminar" } }, student.AccessToken));
        Assert.Equal(CampusVirtualPart.Seminar, saved.Parts["8"]);
        var contents = await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        Assert.Equal((CampusVirtualPart.Seminar, true), (contents.Sections.Single(s => s.Id == 8).Part!.Value, contents.Sections.Single(s => s.Id == 8).Retagged));

        Assert.Equal(HttpStatusCode.BadRequest, (await lab.App.Accounts.Send(HttpMethod.Put, "/me/campus-virtual/courses/3/section-parts",
            new { parts = new Dictionary<string, string> { ["abc"] = "lab" } }, student.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await lab.App.Accounts.Send(HttpMethod.Put, "/me/campus-virtual/courses/3/section-parts",
            new { parts = new Dictionary<string, string> { ["8"] = "info" } }, student.AccessToken)).StatusCode);
        await lab.App.Accounts.Send(HttpMethod.Put, "/me/campus-virtual/courses/3/section-parts", new { parts = new Dictionary<string, string>() },
            student.AccessToken);
        contents = await lab.App.Read<CampusVirtualContents>(await lab.App.Get(student, "/me/campus-virtual/courses/3/contents"));
        Assert.False(contents.Sections.Single(s => s.Id == 8).Retagged);
    }
}
