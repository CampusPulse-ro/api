using System.Net;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Domain.CampusVirtual;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>
/// UPT's staff pages as they are built (measured on cs.upt.ro/people/academic-staff and www.aut.upt.ro/cadre_titulare.php,
/// 2026-12-07), with fictional people: the markup around a name and an address is the sites', nothing else is.
/// </summary>
public static class StaffPagesFixture
{
    public sealed record Person(string Slug, string Title, string Name, string Email);

    /// <summary>One person of cs.upt.ro's list: the address written <c>local (at) domain</c>.</summary>
    public static string CsRow(Person p)
    {
        var at = p.Email.Split('@');
        return $"""
                <div class="people-teaser-row clearfix"><div>
                  <div class="view-content">
                      <div><div class="people-info-left"><div>
                  <div class="view-content">
                      <div>  <div class="people-image-left-profilelink">
                <div class="profileview-button"><a href="/people/profile/{p.Slug}" title="View the profile info">Profile</a></div>
                <a href="/people/profile/{p.Slug}" title="View the profile info">  <img loading="lazy" src="/sites/default/files/x.jpg" alt="Picture of {p.Name}" /></a>
              </div>
            </div></div></div>
            </div><div class="people-info-right"><div>
                  <div class="view-content">
                      <div><div>{p.Title}</div><h3 class="people-teaser-info"><a href="/people/profile/{p.Slug}">{p.Name}</a></h3><div><strong>Lecturer</strong></div><div>    <div class="people-teaser-label">Office Contact</div>
              <div>
                <span class="glyphicon glyphicon-briefcase"></span>&nbsp;
                      Room B5xx
                  </div>
                      <div>
                 <span class="glyphicon glyphicon-envelope"></span>&nbsp;
                 {at[0]} (at) {at[1]}
              </div>
                </div><div class="people-teaser-label">Research Fields and Interests</div><div>Testing.</div>
            </div>
                </div>
            </div></div>
            """;
    }

    /// <summary>A page of cs.upt.ro's list, with its pager (pages counted from 0).</summary>
    public static string CsPage(int pages, IEnumerable<Person> people) =>
        "<html><body><h1>Academic Staff</h1>" + string.Concat(people.Select(CsRow)) + "<nav class=\"pager\"><ul>"
        + string.Concat(Enumerable.Range(0, pages).Select(i => $"""
            <li class="pager__item"><a href="?page={i}" title="Go to page {i + 1}"><span class="visually-hidden">Page</span>{i + 1}</a></li>
            """))
        + "</ul></nav></body></html>";

    /// <summary>aut.upt.ro's list: a <c>persoana</c> block per person, the name in bold, a <c>mailto:</c> link.</summary>
    public static string AutPage(IEnumerable<Person> people) =>
        "<html><body><div id=\"mid_col\"><p class=\"title\" id=\"profesori\">Profesori</p>"
        + string.Concat(people.Select(p => $"""

                      <div class="persoana">
                        <img src="images/staff/{p.Slug}.png" alt="foto {p.Name}">{p.Title} <b>{p.Name}</b><br>
                  <i>cadru didactic</i><br>
                        <a href="mailto:{p.Email}">em@il</a> | <a href="https://www.aut.upt.ro/~{p.Slug}/">w e b</a> | Sala B0xx | Telefon: +40-256-40-00-00
                      </div>
                      <div class="clear"></div>
            """))
        + "</div></body></html>";

    public static readonly Person Teodora = new("teodora-testescu", "Dr. Eng.", "Teodora TESTESCU", "teodora.testescu@cs.upt.ro");

    /// <summary>The lab's TA is on both sites with two addresses: no unique match.</summary>
    public static readonly Person RaduCs = new("radu-asistentescu", "Eng.", "Radu ASISTENTESCU", "radu.asistentescu@cs.upt.ro");

    public static readonly Person RaduAut = new("radu.asistentescu", "As.dr.ing.", "Radu ASISTENTESCU", "radu.asistentescu@aut.upt.ro");

    /// <summary>A private address on the page: never kept.</summary>
    public static readonly Person Private = new("ion-privatescu", "Dr.", "Ion PRIVATESCU", "ion.privatescu@gmail.com");

    public static IEnumerable<Person> Others(string site, int count) =>
        Enumerable.Range(1, count).Select(i => new Person($"{site}-person-{i}", "Prof.dr.ing.", $"Persoana{i} EXEMPLESCU{site.ToUpperInvariant()}",
            $"persoana{i}.exemplescu@{site}.upt.ro"));

    /// <summary>The three pages a refresh reads: cs.upt.ro's two and aut.upt.ro's one.</summary>
    public static void Serve(FakeMoodle web, int autPeople = 10)
    {
        web.WebPages["https://cs.upt.ro/people/academic-staff"] = (HttpStatusCode.OK, CsPage(2, [Teodora, RaduCs, Private, .. Others("cs", 9)]));
        web.WebPages["https://cs.upt.ro/people/academic-staff?page=1"] = (HttpStatusCode.OK, CsPage(2, Others("cs", 14).Skip(9)));
        web.WebPages["https://www.aut.upt.ro/cadre_titulare.php"] = (HttpStatusCode.OK, AutPage([RaduAut, .. Others("aut", autPeople - 1)]));
    }
}

/// <summary>Names made comparable and the two sites' markup read, without a database.</summary>
public sealed class StaffDirectoryRulesTests
{
    [Theory]
    [InlineData("Prof.dr.ing. Daniel CURIAC", "curiac daniel")]
    [InlineData("CURIAC Daniel", "curiac daniel")]
    [InlineData("Ș.l.dr.ing. Ana-Maria POPESCU", "ana maria popescu")]
    [InlineData("Popescu Ana Maria", "ana maria popescu")]
    [InlineData("Ştefan Ţăranu", "stefan taranu")] // the cedilla letters too
    [InlineData("Ștefan ȚĂRANU", "stefan taranu")]
    [InlineData("Ion M. Popescu", "ion popescu")] // an initial is no word
    [InlineData("Conf. dr. habil. ing. Dan &Icirc;NCERCARE", "dan incercare")]
    [InlineData("Dr. Eng.", "")]
    public void A_name_key_has_its_words_without_diacritics_titles_or_order(string name, string key) => Assert.Equal(key, StaffNames.Key(name));

    [Fact]
    public void Cs_upt_ro_lists_names_addresses_and_profiles_page_by_page()
    {
        var page = StaffPagesFixture.CsPage(5, [StaffPagesFixture.Teodora, StaffPagesFixture.Private, StaffPagesFixture.RaduCs]);
        var people = StaffPages.ParseCs(page, StaffPages.CsPageUrl(0));

        Assert.Equal(
        [
            new StaffListing("Teodora TESTESCU", "teodora.testescu@cs.upt.ro", "https://cs.upt.ro/people/profile/teodora-testescu"),
            new StaffListing("Radu ASISTENTESCU", "radu.asistentescu@cs.upt.ro", "https://cs.upt.ro/people/profile/radu-asistentescu"),
        ], people); // the private address is left out
        Assert.Equal(5, StaffPages.CsPageCount(page));
        Assert.Equal(1, StaffPages.CsPageCount("<html>no pager</html>"));
        Assert.Equal(StaffPages.MaxPages, StaffPages.CsPageCount("<a href=\"?page=500\">"));
        Assert.Equal("https://cs.upt.ro/people/academic-staff?page=3", StaffPages.CsPageUrl(3).AbsoluteUri);
    }

    [Fact]
    public void Aut_upt_ro_lists_names_and_mailto_addresses()
    {
        var people = StaffPages.ParseAut(StaffPagesFixture.AutPage([StaffPagesFixture.RaduAut, StaffPagesFixture.Private]), StaffPages.Aut.IndexUrl);
        Assert.Equal([new StaffListing("Radu ASISTENTESCU", "radu.asistentescu@aut.upt.ro", "https://www.aut.upt.ro/cadre_titulare.php")], people);
    }

    [Theory]
    [InlineData("Ana.Pop@CS.UPT.RO", "ana.pop@cs.upt.ro")]
    [InlineData("ana.pop@upt.ro", "ana.pop@upt.ro")]
    [InlineData("ana.pop@student.upt.ro", "ana.pop@student.upt.ro")]
    [InlineData("ana.pop@gmail.com", null)]
    [InlineData("ana.pop@upt.ro.example.com", null)]
    [InlineData("ana pop@upt.ro", null)]
    public void Only_a_upt_work_address_is_kept(string raw, string? kept) => Assert.Equal(kept, StaffPages.UptEmail(raw));
}

/// <summary>The weekly refresh against the pages served by the fake handler.</summary>
public sealed class StaffDirectoryRefreshTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    private static CampusVirtualApp App(PostgresAppFactory factory) =>
        new(factory, settings: new Dictionary<string, string> { ["CampusVirtual:StaffDirectory:PageDelaySeconds"] = "0" });

    private static async Task<List<StaffDirectoryEntry>> Rows(PostgresAppFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.StaffDirectory.AsNoTracking().OrderBy(e => e.Source).ThenBy(e => e.NameKey).ToListAsync();
    }

    [PostgresFact]
    public async Task The_pages_are_read_weekly_one_at_a_time_and_a_bad_read_keeps_what_is_stored()
    {
        using var app = App(factory);
        StaffPagesFixture.Serve(app.Moodle);
        var refresher = app.Accounts.App.Services.GetRequiredService<StaffDirectoryRefresher>();

        Assert.Equal(["cs", "aut"], await refresher.RefreshDueAsync(CancellationToken.None));
        Assert.Equal(["https://cs.upt.ro/people/academic-staff", "https://cs.upt.ro/people/academic-staff?page=1", "https://www.aut.upt.ro/cadre_titulare.php"],
            app.Moodle.WebPagesAsked);
        var rows = await Rows(factory);
        Assert.Equal((16, 10), (rows.Count(r => r.Source == "cs"), rows.Count(r => r.Source == "aut"))); // 2 + 14 others; the private one left out
        var teodora = Assert.Single(rows, r => r.NameKey == "teodora testescu");
        Assert.Equal(("Teodora TESTESCU", "teodora.testescu@cs.upt.ro", "https://cs.upt.ro/people/profile/teodora-testescu"),
            (teodora.Name, teodora.Email, teodora.PageUrl));
        Assert.DoesNotContain(rows, r => r.Email.EndsWith("gmail.com", StringComparison.Ordinal));

        // Fresh: nothing read for a week.
        app.Accounts.Clock.Advance(TimeSpan.FromDays(6));
        Assert.Empty(await refresher.RefreshDueAsync(CancellationToken.None));
        Assert.Equal(3, app.Moodle.WebPagesAsked.Count);

        // A week on, one site fails and the other has too few people: both keep their rows.
        app.Accounts.Clock.Advance(TimeSpan.FromDays(2));
        app.Moodle.WebPages["https://cs.upt.ro/people/academic-staff?page=1"] = (HttpStatusCode.InternalServerError, "<html>error</html>");
        app.Moodle.WebPages["https://www.aut.upt.ro/cadre_titulare.php"] = (HttpStatusCode.OK, StaffPagesFixture.AutPage(StaffPagesFixture.Others("aut", 4)));
        Assert.Empty(await refresher.RefreshDueAsync(CancellationToken.None));
        Assert.Equal(rows.Select(r => (r.Id, r.FetchedAt)), (await Rows(factory)).Select(r => (r.Id, r.FetchedAt)));

        // Back: each source's rows replaced by what the pages now say.
        StaffPagesFixture.Serve(app.Moodle, autPeople: 12);
        Assert.Equal(["cs", "aut"], await refresher.RefreshDueAsync(CancellationToken.None));
        var after = await Rows(factory);
        Assert.Equal((16, 12), (after.Count(r => r.Source == "cs"), after.Count(r => r.Source == "aut")));
        Assert.All(after, r => Assert.True(r.FetchedAt > teodora.FetchedAt));
    }
}
