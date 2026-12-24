using System.Globalization;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.Timetable;
using CampusPulse.Domain.Users;

namespace CampusPulse.Api.Push;

/// <summary>A text in both languages of the apps. What isn't ours to translate (a course's name, a message) is the same in both.</summary>
public readonly record struct Words(string En, string Ro)
{
    public static implicit operator Words(string same) => new(same ?? throw new ArgumentNullException(nameof(same)), same);

    /// <summary>English when the app never said its language.</summary>
    public string In(AppLanguage? language) => language == AppLanguage.Ro ? Ro : En;
}

/// <summary>
/// Every line a notification says in our words (the inbox and the phones), in both languages: all in this file, to be read together.
/// The Romanian ones take the words the apps use (temă, termen, test, încercare, feedback), and put a name first with a colon where the
/// sentence would need its gender.
/// </summary>
public static class NotificationTexts
{
    // --- classes ---

    /// <summary>"MSA in 15 min"</summary>
    public static Words ClassStarts(string subject, int minutes) => new($"{subject} in {minutes} min", $"{subject} în {minutes} min");

    /// <summary>"Lab · 303CP": the kinds and the room, whichever there are, else the subject.</summary>
    public static Words ClassDetails(IReadOnlyList<ActivityKind> kinds, string? room, string subject)
    {
        string Of(Func<ActivityKind, string> name) =>
            string.Join(" · ", new[] { string.Join(" + ", kinds.Select(name)), room }.Where(part => !string.IsNullOrEmpty(part))) is { Length: > 0 } text ? text : subject;
        return new Words(Of(k => k.ToString()), Of(k => k switch
        {
            ActivityKind.Course => "Curs",
            ActivityKind.Lab => "Laborator",
            ActivityKind.Seminar => "Seminar",
            ActivityKind.Project => "Proiect",
            ActivityKind.Facultative => "Facultativ",
            _ => k.ToString(),
        }));
    }

    // --- a new semester ---

    public static Words PickGroup(int semester) => new($"Pick your group for semester {semester}", $"Alege-ți grupa pentru semestrul {semester}");

    public static Words GroupIsGone(string programme, int year, string series, string group) => new(
        $"Your group ({programme}, year {year}{(series.Length > 0 ? $", series {series}" : "")}, {group}) isn't in the new timetable. Until you pick one, your week is empty and you get no class reminders.",
        $"Grupa ta ({programme}, anul {year}{(series.Length > 0 ? $", seria {series}" : "")}, {group}) nu e în noul orar. Până alegi alta, săptămâna ta e goală și nu primești mementouri pentru ore.");

    public static Words ChooseSubjects(int semester) => new($"Choose your subjects for semester {semester}", $"Alege-ți materiile pentru semestrul {semester}");

    public static Words SubjectsAreMissing(int semester) => new(
        $"Semester {semester} has optional subjects or lab times for you to pick. Until you choose, they aren't in your timetable and you get no reminders for them.",
        $"În semestrul {semester} ai de ales materii opționale sau ore de laborator. Până le alegi, nu apar în orar și nu primești mementouri pentru ele.");

    /// <summary>Under the subject's name.</summary>
    public static readonly Words ClassTimeChanged = new("Your class time changed. Pick a new one.", "S-a schimbat ora. Alege din nou.");

    // --- quizzes ---

    public static Words QuizOpensIn(string quiz, int minutes, DateTimeOffset opens, DateTimeOffset now) =>
        new($"{quiz} opens in {minutes} min, at {SinceEn(opens, now)}", $"{quiz} se deschide în {minutes} min, la {Clock(opens)}");

    public static Words QuizIsOpen(string quiz, DateTimeOffset? closes, DateTimeOffset now) => closes is { } at
        ? new($"{quiz} is open, closes {SinceEn(at, now)}", $"{quiz} s-a deschis, se închide {(SameDay(at, now) ? $"la {Clock(at)}" : WhenRo(at))}")
        : new($"{quiz} is open", $"{quiz} s-a deschis");

    /// <summary>Campus Virtual's notice, days ahead (or read late).</summary>
    public static Words QuizOpens(string quiz, DateTimeOffset? opens, DateTimeOffset now) => opens is not { } at
        ? new($"{quiz} opens soon", $"{quiz} se deschide în curând")
        : at > now
            ? new($"{quiz} opens {WhenEn(at)}", $"{quiz} se deschide {WhenRo(at)}")
            : new($"{quiz} opened {WhenEn(at)}", $"{quiz} s-a deschis {WhenRo(at)}");

    public static Words QuizTimeUp(string quiz) => new($"{quiz}: your time is up and the attempt isn't handed in. Hand it in now, or it won't count",
        $"{quiz}: timpul a expirat și încercarea nu e trimisă. Trimite-o acum, altfel nu va conta");

    public static Words QuizHandedIn(string quiz) => new($"{quiz}: your attempt was handed in", $"{quiz}: încercarea ta a fost trimisă");

    // --- sign-ups (lab slots, a choice) ---

    public static Words SignupIsOpen(string signup, int? places) => places is { } n
        ? new(string.Create(CultureInfo.InvariantCulture, $"{signup}: open now. {n} {(n == 1 ? "place" : "places")}"), $"{signup}: înscrierea s-a deschis. {CountRo(n, "loc", "locuri")}")
        : new($"{signup}: open now", $"{signup}: înscrierea s-a deschis");

    // --- assignments ---

    public static Words AssignmentDue(string assignment, DateTimeOffset? due) => due is { } at
        ? new($"{assignment} is due {WhenEn(at)}", $"{assignment}: termen {WhenRo(at)}")
        : new($"{assignment} is due soon", $"{assignment}: termenul se apropie");

    /// <summary>For one with a cut-off date and no due date.</summary>
    public static Words AssignmentCloses(string assignment, DateTimeOffset at) => new($"{assignment} closes {WhenEn(at)}", $"{assignment} se închide {WhenRo(at)}");

    /// <summary><paramref name="until"/>: the end of late work; null with <paramref name="lateWork"/>: accepted, with no end.</summary>
    public static Words AssignmentWasDue(string assignment, DateTimeOffset? due, DateTimeOffset? until, bool lateWork)
    {
        var (en, ro) = due is { } at
            ? ($"{assignment} was due {WhenEn(at)} and wasn't handed in", $"{assignment}: termenul a fost {WhenRo(at)} și nu s-a predat")
            : ($"{assignment} is overdue and wasn't handed in", $"{assignment}: termenul a trecut și nu s-a predat");
        return until is { } end ? new($"{en}. Late work is accepted until {WhenEn(end)}", $"{ro}. Se mai primesc teme întârziate până {WhenRo(end)}")
            : lateWork ? new($"{en}. Late work is accepted", $"{ro}. Se mai primesc teme întârziate")
            : new(en, ro);
    }

    public static readonly Words DueInAWeek = new("Due in a week", "De predat într-o săptămână");

    public static Words AssignmentsDueOn(DateTimeOffset? day) => day is { } at
        ? new($"You have assignments due on {RomanianTime.Local(at).ToString("ddd d MMM", English)}", $"Ai teme de predat {LongDayRo(at)}")
        : new("You have assignments due in a week", "Ai teme de predat peste o săptămână");

    public static Words HandedInForYou(string assignment) => new($"{assignment} was handed in for you", $"{assignment}: altcineva a predat pentru tine");

    // --- grades ---

    /// <summary>"Lab 1: 9.25 / 10"; <paramref name="text"/> for a scale's word.</summary>
    public static Words Grade(string item, double? grade, double max, string? text)
    {
        string In(NumberFormatInfo numbers) => $"{item}: {text ?? $"{grade?.ToString("0.##", numbers)} / {max.ToString("0.##", numbers)}"}";
        return new Words(In(NumberFormatInfo.InvariantInfo), In(RomanianNumbers));
    }

    public static Words NewFeedback(string assignment) => new($"New feedback on {assignment}", $"Feedback nou la {assignment}");

    /// <summary>Graded, with no grade to tell.</summary>
    public static Words Graded(string activity) => new($"{activity} was graded", $"{activity}: notarea e gata");

    // --- forums ---

    public static Words NewDiscussion(string name) => new($"New discussion: {name}", $"Discuție nouă: {name}");

    public static Words NewReply(string name) => new($"New reply: {name}", $"Răspuns nou: {name}");

    public static Words NewPost(string name) => new($"New post: {name}", $"Postare nouă: {name}");

    // --- the account ---

    public static readonly Words AccessEnded = new("Campus Virtual access ended", "Accesul la Campus Virtual a expirat");

    public static readonly Words AccessEndedBody = new("Connect again to get your grades, messages and reminders. Campus Virtual asks for this every 12 weeks.",
        "Conectează-te din nou ca să primești notele, mesajele și mementourile. Campus Virtual cere asta la fiecare 12 săptămâni.");

    public static readonly Words Test = new("CampusPulse test notification", "Notificare de test de la CampusPulse");

    // --- dates and numbers, in Romanian time ---

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");
    private static readonly NumberFormatInfo RomanianNumbers = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = "." };

    // As the apps' own (Intl, ro-RO), written out: a server's ICU version doesn't change them.
    private static readonly string[] DaysRo = ["dum.", "lun.", "mar.", "mie.", "joi", "vin.", "sâm."];
    private static readonly string[] LongDaysRo = ["duminică", "luni", "marți", "miercuri", "joi", "vineri", "sâmbătă"];
    private static readonly string[] MonthsRo = ["ian.", "feb.", "mar.", "apr.", "mai", "iun.", "iul.", "aug.", "sept.", "oct.", "nov.", "dec."];
    private static readonly string[] LongMonthsRo =
        ["ianuarie", "februarie", "martie", "aprilie", "mai", "iunie", "iulie", "august", "septembrie", "octombrie", "noiembrie", "decembrie"];

    /// <summary>"Thu 24 Dec, 23:43"; the day also for today, since the line stays in the inbox.</summary>
    private static string WhenEn(DateTimeOffset instant) => RomanianTime.Local(instant).ToString("ddd d MMM, HH:mm", English);

    /// <summary>"joi, 24 dec., 23:43"</summary>
    private static string WhenRo(DateTimeOffset instant)
    {
        var local = RomanianTime.Local(instant);
        return string.Create(CultureInfo.InvariantCulture, $"{DaysRo[(int)local.DayOfWeek]}, {local.Day} {MonthsRo[local.Month - 1]}, {local:HH:mm}");
    }

    /// <summary>"joi, 24 decembrie"</summary>
    private static string LongDayRo(DateTimeOffset instant)
    {
        var local = RomanianTime.Local(instant);
        return string.Create(CultureInfo.InvariantCulture, $"{LongDaysRo[(int)local.DayOfWeek]}, {local.Day} {LongMonthsRo[local.Month - 1]}");
    }

    private static string Clock(DateTimeOffset instant) => RomanianTime.Local(instant).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static bool SameDay(DateTimeOffset a, DateTimeOffset b) => RomanianTime.DateOf(a) == RomanianTime.DateOf(b);

    /// <summary>The time today, else the day too: for what is minutes or hours away.</summary>
    private static string SinceEn(DateTimeOffset instant, DateTimeOffset now) => SameDay(instant, now) ? Clock(instant) : WhenEn(instant);

    /// <summary>"1 loc", "2 locuri", "20 de locuri": Romanian says "de" from 20 on, but for numbers that end in 01 to 19.</summary>
    public static string CountRo(int n, string one, string many)
    {
        var number = n.ToString(CultureInfo.InvariantCulture);
        return n == 1 ? $"{number} {one}" : n == 0 || n % 100 is >= 1 and <= 19 ? $"{number} {many}" : $"{number} de {many}";
    }
}
