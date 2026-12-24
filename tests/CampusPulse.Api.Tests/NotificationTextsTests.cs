using System.Net;
using System.Text.Json;
using CampusPulse.Api.CampusVirtual;
using CampusPulse.Api.Push;
using CampusPulse.Api.Users;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Timetable;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>What the notifications say, in both languages (CampusPulse-ro/api#205).</summary>
public sealed class NotificationTextsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero); // a Tuesday, 12:00 in Romania
    private static readonly DateTimeOffset Thursday = new(2026, 12, 24, 21, 43, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Monday = new(2026, 12, 21, 21, 43, 0, TimeSpan.Zero);

    [Fact]
    public void Every_line_reads_right_in_both_languages()
    {
        (Words Words, string En, string Ro)[] lines =
        [
            (NotificationTexts.ClassStarts("MSA", 15), "MSA in 15 min", "MSA în 15 min"),
            (NotificationTexts.ClassDetails([ActivityKind.Lab, ActivityKind.Project], "303CP", "Mobile Systems"), "Lab + Project · 303CP", "Laborator + Proiect · 303CP"),
            (NotificationTexts.ClassDetails([], null, "Mobile Systems"), "Mobile Systems", "Mobile Systems"),
            (NotificationTexts.PickGroup(2), "Pick your group for semester 2", "Alege-ți grupa pentru semestrul 2"),
            (NotificationTexts.GroupIsGone("Calculatoare și Tehnologia Informației (RO)", 1, "D", "1.1"),
                "Your group (Calculatoare și Tehnologia Informației (RO), year 1, series D, 1.1) isn't in the new timetable. Until you pick one, your week is empty and you get no class reminders.",
                "Grupa ta (Calculatoare și Tehnologia Informației (RO), anul 1, seria D, 1.1) nu e în noul orar. Până alegi alta, săptămâna ta e goală și nu primești mementouri pentru ore."),
            (NotificationTexts.GroupIsGone("Master SE", 1, "", "1"), "Your group (Master SE, year 1, 1) isn't in the new timetable. Until you pick one, your week is empty and you get no class reminders.",
                "Grupa ta (Master SE, anul 1, 1) nu e în noul orar. Până alegi alta, săptămâna ta e goală și nu primești mementouri pentru ore."),
            (NotificationTexts.ClassTimeChanged, "Your class time changed. Pick a new one.", "S-a schimbat ora. Alege din nou."),
            (NotificationTexts.ChooseSubjects(2), "Choose your subjects for semester 2", "Alege-ți materiile pentru semestrul 2"),
            (NotificationTexts.SubjectsAreMissing(2), "Semester 2 has optional subjects or lab times for you to pick. Until you choose, they aren't in your timetable and you get no reminders for them.",
                "În semestrul 2 ai de ales materii opționale sau ore de laborator. Până le alegi, nu apar în orar și nu primești mementouri pentru ele."),
            (NotificationTexts.QuizOpensIn("Test 1", 10, Now.AddMinutes(10), Now), "Test 1 opens in 10 min, at 12:10", "Test 1 se deschide în 10 min, la 12:10"),
            (NotificationTexts.QuizIsOpen("Test 1", Now.AddHours(2), Now), "Test 1 is open, closes 14:00", "Test 1 s-a deschis, se închide la 14:00"),
            (NotificationTexts.QuizIsOpen("Test 1", Thursday, Now), "Test 1 is open, closes Thu 24 Dec, 23:43", "Test 1 s-a deschis, se închide joi, 24 dec., 23:43"),
            (NotificationTexts.QuizIsOpen("Test 1", null, Now), "Test 1 is open", "Test 1 s-a deschis"),
            (NotificationTexts.QuizOpens("Test 1", Thursday, Now), "Test 1 opens Thu 24 Dec, 23:43", "Test 1 se deschide joi, 24 dec., 23:43"),
            (NotificationTexts.QuizOpens("Test 1", Monday, Now), "Test 1 opened Mon 21 Dec, 23:43", "Test 1 s-a deschis lun., 21 dec., 23:43"),
            (NotificationTexts.QuizOpens("Test 1", null, Now), "Test 1 opens soon", "Test 1 se deschide în curând"),
            (NotificationTexts.QuizTimeUp("Test 1"), "Test 1: your time is up and the attempt isn't handed in. Hand it in now, or it won't count",
                "Test 1: timpul a expirat și încercarea nu e trimisă. Trimite-o acum, altfel nu va conta"),
            (NotificationTexts.QuizHandedIn("Test 1"), "Test 1: your attempt was handed in", "Test 1: încercarea ta a fost trimisă"),
            (NotificationTexts.SignupIsOpen("Laboratoare", 1), "Laboratoare: open now. 1 place", "Laboratoare: înscrierea s-a deschis. 1 loc"),
            (NotificationTexts.SignupIsOpen("Laboratoare", 12), "Laboratoare: open now. 12 places", "Laboratoare: înscrierea s-a deschis. 12 locuri"),
            (NotificationTexts.SignupIsOpen("Laboratoare", 40), "Laboratoare: open now. 40 places", "Laboratoare: înscrierea s-a deschis. 40 de locuri"),
            (NotificationTexts.SignupIsOpen("Laboratoare", null), "Laboratoare: open now", "Laboratoare: înscrierea s-a deschis"),
            (NotificationTexts.AssignmentDue("Tema 1", Thursday), "Tema 1 is due Thu 24 Dec, 23:43", "Tema 1: termen joi, 24 dec., 23:43"),
            (NotificationTexts.AssignmentDue("Tema 1", null), "Tema 1 is due soon", "Tema 1: termenul se apropie"),
            (NotificationTexts.AssignmentCloses("Tema 1", Thursday), "Tema 1 closes Thu 24 Dec, 23:43", "Tema 1 se închide joi, 24 dec., 23:43"),
            (NotificationTexts.AssignmentWasDue("Tema 1", Monday, null, false), "Tema 1 was due Mon 21 Dec, 23:43 and wasn't handed in", "Tema 1: termenul a fost lun., 21 dec., 23:43 și nu s-a predat"),
            (NotificationTexts.AssignmentWasDue("Tema 1", Monday, null, true), "Tema 1 was due Mon 21 Dec, 23:43 and wasn't handed in. Late work is accepted",
                "Tema 1: termenul a fost lun., 21 dec., 23:43 și nu s-a predat. Se mai primesc teme întârziate"),
            (NotificationTexts.AssignmentWasDue("Tema 1", Monday, Thursday, true), "Tema 1 was due Mon 21 Dec, 23:43 and wasn't handed in. Late work is accepted until Thu 24 Dec, 23:43",
                "Tema 1: termenul a fost lun., 21 dec., 23:43 și nu s-a predat. Se mai primesc teme întârziate până joi, 24 dec., 23:43"),
            (NotificationTexts.AssignmentWasDue("Tema 1", null, null, false), "Tema 1 is overdue and wasn't handed in", "Tema 1: termenul a trecut și nu s-a predat"),
            (NotificationTexts.DueInAWeek, "Due in a week", "De predat într-o săptămână"),
            (NotificationTexts.AssignmentsDueOn(Now.AddDays(7)), "You have assignments due on Tue 29 Dec", "Ai teme de predat marți, 29 decembrie"),
            (NotificationTexts.AssignmentsDueOn(null), "You have assignments due in a week", "Ai teme de predat peste o săptămână"),
            (NotificationTexts.HandedInForYou("Proiect"), "Proiect was handed in for you", "Proiect: altcineva a predat pentru tine"),
            (NotificationTexts.Grade("Tema 1", 9.25, 10, null), "Tema 1: 9.25 / 10", "Tema 1: 9,25 / 10"),
            (NotificationTexts.Grade("Tema 1", 2, 2, "Admis"), "Tema 1: Admis", "Tema 1: Admis"),
            (NotificationTexts.NewFeedback("Tema 1"), "New feedback on Tema 1", "Feedback nou la Tema 1"),
            (NotificationTexts.Graded("Test 1"), "Test 1 was graded", "Test 1: notarea e gata"),
            (NotificationTexts.NewDiscussion("Examen"), "New discussion: Examen", "Discuție nouă: Examen"),
            (NotificationTexts.NewReply("Examen"), "New reply: Examen", "Răspuns nou: Examen"),
            (NotificationTexts.NewPost("Examen"), "New post: Examen", "Postare nouă: Examen"),
            (NotificationTexts.AccessEnded, "Campus Virtual access ended", "Accesul la Campus Virtual a expirat"),
            (NotificationTexts.AccessEndedBody, "Connect again to get your grades, messages and reminders. Campus Virtual asks for this every 12 weeks.",
                "Conectează-te din nou ca să primești notele, mesajele și mementourile. Campus Virtual cere asta la fiecare 12 săptămâni."),
            (NotificationTexts.Test, "CampusPulse test notification", "Notificare de test de la CampusPulse"),
        ];
        Assert.All(lines, line => Assert.Equal((line.En, line.Ro), (line.Words.En, line.Words.Ro)));

        // None is missing here: every line of the file has its pair above.
        var names = typeof(NotificationTexts).GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => m is System.Reflection.MethodInfo { ReturnType: var type } && type == typeof(Words) || m is System.Reflection.FieldInfo).Select(m => m.Name).Distinct();
        Assert.Equal(28, names.Count());
    }

    [Theory]
    [InlineData(0, "0 locuri")]
    [InlineData(1, "1 loc")]
    [InlineData(2, "2 locuri")]
    [InlineData(19, "19 locuri")]
    [InlineData(20, "20 de locuri")]
    [InlineData(100, "100 de locuri")]
    [InlineData(101, "101 locuri")]
    [InlineData(119, "119 locuri")]
    [InlineData(120, "120 de locuri")]
    public void Romanian_counts_with_de_from_twenty_on(int n, string text) => Assert.Equal(text, NotificationTexts.CountRo(n, "loc", "locuri"));

    [Fact]
    public void Dates_have_the_day_and_month_names_the_apps_show()
    {
        var days = Enumerable.Range(0, 7).Select(d => NotificationTexts.QuizOpens("T", Now.AddDays(d), Now.AddDays(-1)).Ro["T se deschide ".Length..].Split(',')[0]);
        Assert.Equal(["mar.", "mie.", "joi", "vin.", "sâm.", "dum.", "lun."], days);
        var months = Enumerable.Range(1, 12).Select(m => NotificationTexts.QuizOpens("T", new DateTimeOffset(2027, m, 15, 10, 0, 0, TimeSpan.Zero), Now).Ro.Split(' ')[^2].TrimEnd(','));
        Assert.Equal(["ian.", "feb.", "mar.", "apr.", "mai", "iun.", "iul.", "aug.", "sept.", "oct.", "nov.", "dec."], months);
    }
}

/// <summary>Whose language a notification comes in: the inbox in the student's (the last one an app said), each phone in its own.</summary>
public sealed class NotificationLanguageTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    [PostgresFact]
    public async Task The_inbox_takes_the_last_language_an_app_said_and_each_phone_its_own()
    {
        using var app = new CampusVirtualApp(factory);
        var student = await app.ConnectedStudent(moodleUserId: 3);
        async Task<MeResponse> Me() => await app.Read<MeResponse>(await app.Get(student, "/me"));
        async Task Device(string token, object? language) => Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/devices",
            language is null ? new { token, platform = "android" } : new { token, platform = "android", language }, student.AccessToken)).IsSuccessStatusCode);
        async Task<HttpStatusCode> Say(object body) => (await app.Accounts.Send(HttpMethod.Put, "/me/language", body, student.AccessToken)).StatusCode;
        async Task Tell(string key)
        {
            await using var scope = app.Accounts.App.Services.CreateAsyncScope();
            var line = NotificationTexts.NewFeedback("Tema 1");
            await scope.ServiceProvider.GetRequiredService<Notifier>().AddAsync(student.Id, [new NewNotification(NotificationKind.Grade, key, 3, "Curs", line, null, "Curs", line)], default);
        }

        Dictionary<string, string> Pushed(int send) => app.Moodle.Expo.Sends[send].Body.EnumerateArray()
            .ToDictionary(m => m.GetProperty("to").GetString()!, m => m.GetProperty("body").GetString()!);
        async Task<List<string>> Inbox() => [.. (await app.Read<NotificationPage>(await app.Get(student, "/me/notifications"))).Items.Select(i => i.Body)];

        // Nobody said a language: English, as before.
        var (old, romanian) = (PushTesting.NewToken(), PushTesting.NewToken());
        await Device(old, null);
        Assert.Null((await Me()).Language);
        await Tell("a");
        Assert.Equal("New feedback on Tema 1", Pushed(0)[old]);

        // A phone in Romanian: its pushes, the inbox from now on, and the older app's phone, which says nothing, too.
        await Device(romanian, "ro");
        Assert.Equal(AppLanguage.Ro, (await Me()).Language);
        app.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        await Tell("b");
        Assert.Equal(("Feedback nou la Tema 1", "Feedback nou la Tema 1"), (Pushed(1)[old], Pushed(1)[romanian]));
        Assert.Equal(["Feedback nou la Tema 1", "New feedback on Tema 1"], await Inbox());

        // The web app in English: the inbox and the phone without a language of its own follow it; the Romanian phone stays Romanian.
        Assert.Equal(HttpStatusCode.NoContent, await Say(new { language = "en" }));
        app.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        await Tell("c");
        Assert.Equal(("New feedback on Tema 1", "Feedback nou la Tema 1"), (Pushed(2)[old], Pushed(2)[romanian]));
        Assert.Equal("New feedback on Tema 1", (await Inbox())[0]);

        Assert.Equal(HttpStatusCode.BadRequest, await Say(new { language = "de" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Say(new { }));
        Assert.Equal(AppLanguage.En, (await Me()).Language);

        Assert.True((await app.Accounts.Send(HttpMethod.Post, "/me/notifications/test", null, student.AccessToken)).IsSuccessStatusCode);
        Assert.Equal(("CampusPulse test notification", "Notificare de test de la CampusPulse"), (Pushed(3)[old], Pushed(3)[romanian]));
    }
}
