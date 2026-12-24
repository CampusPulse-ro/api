using System.Net;
using CampusPulse.Domain.Users;

namespace CampusPulse.Api.Accounts.Email;

/// <summary>The language of the sign-in email: the app's.</summary>
public enum SignInLanguage
{
    En,
    Ro,
}

/// <summary>What a code is for: signing in by email, reconnecting UPT to the account, adding this address to an account,
/// making it the account's email in place of another, (sent to the account's current address) confirming that change,
/// (sent to the address the account had before its email changed) unlinking UPT, or (sent to the account's address) linking it.
/// The email says which, so nobody gets a "sign-in code" they didn't ask to sign in with.</summary>
public enum CodePurpose
{
    SignIn,
    ReconnectUpt,
    AddEmail,
    ChangeEmail,
    ConfirmEmailChange,
    UnlinkUpt,
    LinkUpt,
}

/// <summary>
/// The code email, written not to look like phishing (#73: Outlook at UPT filed it as Junk, <c>CAT:PHISH</c>, though SPF,
/// DKIM and DMARC passed): no code in the subject, one plain line on who sends it and why, never the recipient's
/// organisation named ("your UPT account" from outside UPT reads as impersonation), the code large, when it expires
/// (<see cref="EmailSignInCode.Lifetime"/>), to ignore it when it wasn't asked for, and one link, to the app's own site
/// on the sender's domain. Plain text and the same in simple HTML.
/// </summary>
public static class SignInEmail
{
    /// <summary>The app's site: the only link in the email. Fixed, so it is on the sender's domain only while
    /// <c>Email__From</c> stays on campuspulse.thorsp.net (the default).</summary>
    public const string SiteUrl = "https://campuspulse.thorsp.net";

    /// <param name="changeTo">For <see cref="CodePurpose.ConfirmEmailChange"/>: the address the account's email would
    /// change to, shown masked.</param>
    public static EmailMessage Compose(string to, string code, SignInLanguage language, CodePurpose purpose = CodePurpose.SignIn,
        string? changeTo = null) =>
        language == SignInLanguage.Ro
            ? purpose switch
            {
                CodePurpose.ConfirmEmailChange => Message(to, "Confirmă noua adresă de email a contului tău CampusPulse",
                    "Cineva conectat la contul tău în CampusPulse, o aplicație de campus făcută de studenți, a cerut să-i schimbe adresa de "
                    + $"email în {(changeTo is null ? "o altă adresă" : Emails.Mask(changeTo))}. Dacă ai fost tu, confirmă cu acest cod.",
                    "Codul de confirmare:", code, RoFooter, "ro"),
                CodePurpose.UnlinkUpt => Message(to, "Confirmă o schimbare la contul tău CampusPulse",
                    "Cineva conectat la contul tău în CampusPulse, o aplicație de campus făcută de studenți, a cerut să elimine o metodă de "
                    + "conectare din el. Dacă ai fost tu, confirmă cu acest cod.",
                    "Codul de confirmare:", code, RoFooter, "ro"),
                CodePurpose.LinkUpt => Message(to, "Confirmă o nouă metodă de conectare la contul tău CampusPulse",
                    "Cineva conectat la contul tău în CampusPulse, o aplicație de campus făcută de studenți, a cerut să adauge o metodă de "
                    + "conectare la el. Dacă ai fost tu, confirmă cu acest cod.",
                    "Codul de confirmare:", code, RoFooter, "ro"),
                CodePurpose.ReconnectUpt => Message(to, "Codul tău de reconectare CampusPulse",
                    "Tu (sau cineva care îți folosește adresa) ai cerut să reconectezi o metodă de conectare la contul pe care îl folosești în "
                    + "CampusPulse, o aplicație de campus făcută de studenți.",
                    "Codul tău:", code, RoFooter, "ro"),
                CodePurpose.ChangeEmail => Message(to, "Confirmă noua ta adresă pentru CampusPulse",
                    "Tu (sau cineva care îți folosește adresa) ai cerut ca această adresă să devină adresa de email a unui cont CampusPulse, o "
                    + "aplicație de campus făcută de studenți.",
                    "Codul de confirmare:", code, RoFooter, "ro"),
                CodePurpose.AddEmail => Message(to, "Confirmă adresa ta pentru CampusPulse",
                    "Tu (sau cineva care îți folosește adresa) ai cerut să adaugi această adresă la un cont CampusPulse, o aplicație de "
                    + "campus făcută de studenți.",
                    "Codul de confirmare:", code, RoFooter, "ro"),
                _ => Message(to, "Codul tău de conectare CampusPulse",
                    "Tu (sau cineva care îți folosește adresa) ai cerut să te conectezi la CampusPulse, o aplicație de campus făcută de studenți.",
                    "Codul tău de conectare:", code, RoFooter, "ro"),
            }
            : purpose switch
            {
                CodePurpose.ConfirmEmailChange => Message(to, "Confirm the new email of your CampusPulse account",
                    "Someone signed in to your account on CampusPulse, a student-made campus app, asked to change its email to "
                    + $"{(changeTo is null ? "another address" : Emails.Mask(changeTo))}. If it was you, confirm it with this code.",
                    "Your confirmation code:", code, EnFooter, "en"),
                CodePurpose.UnlinkUpt => Message(to, "Confirm a change to your CampusPulse account",
                    "Someone signed in to your account on CampusPulse, a student-made campus app, asked to remove a sign-in method from it. "
                    + "If it was you, confirm it with this code.",
                    "Your confirmation code:", code, EnFooter, "en"),
                CodePurpose.LinkUpt => Message(to, "Confirm a new way to sign in to your CampusPulse account",
                    "Someone signed in to your account on CampusPulse, a student-made campus app, asked to add a sign-in method to it. "
                    + "If it was you, confirm it with this code.",
                    "Your confirmation code:", code, EnFooter, "en"),
                CodePurpose.ReconnectUpt => Message(to, "Your CampusPulse reconnection code",
                    "You (or someone using your address) asked to reconnect a sign-in method to the account you use with CampusPulse, a "
                    + "student-made campus app.",
                    "Your code:", code, EnFooter, "en"),
                CodePurpose.ChangeEmail => Message(to, "Confirm your new email for CampusPulse",
                    "You (or someone using your address) asked to make this address the email of an account on CampusPulse, a student-made "
                    + "campus app.",
                    "Your confirmation code:", code, EnFooter, "en"),
                CodePurpose.AddEmail => Message(to, "Confirm your address for CampusPulse",
                    "You (or someone using your address) asked to add this address to an account on CampusPulse, a student-made campus app.",
                    "Your confirmation code:", code, EnFooter, "en"),
                _ => Message(to, "Your CampusPulse sign-in code",
                    "You (or someone using your address) asked to sign in to CampusPulse, a student-made campus app.",
                    "Your sign-in code:", code, EnFooter, "en"),
            };

    private static readonly string EnFooter =
        $"It expires in {EnMinutes(Minutes)}. If it wasn't you, ignore this email: nothing happens without the code.";

    private static readonly string RoFooter =
        $"Codul expiră în {RoMinutes(Minutes)}. Dacă nu ai fost tu, ignoră acest email: fără cod nu se întâmplă nimic.";

    /// <summary>The code's lifetime in whole minutes, from the code itself, so the email can't promise another one.</summary>
    private static int Minutes => (int)EmailSignInCode.Lifetime.TotalMinutes;

    public static string EnMinutes(int n) => n == 1 ? "1 minute" : $"{n} minutes";

    /// <summary>Romanian puts "de" before the noun when the last two digits are 00 or 20–99 (20 de minute, 101 minute,
    /// 120 de minute).</summary>
    public static string RoMinutes(int n) => n == 1 ? "1 minut" : n % 100 is 0 or >= 20 ? $"{n} de minute" : $"{n} minute";

    /// <summary>
    /// The notice to an account's previous address after its email was changed (#75): where codes go now
    /// (<paramref name="newEmail"/>, masked), and whom to tell when it wasn't the owner. A change needs only a session
    /// and the new address, so this is how an owner learns that someone else holding their session moved the account.
    /// No code and the same one link as the code emails.
    /// </summary>
    public static EmailMessage EmailChanged(string to, string newEmail, SignInLanguage language)
    {
        var masked = Emails.Mask(newEmail);
        Func<string, string> what = language == SignInLanguage.Ro
            ? address => $"Adresa de email a contului tău în CampusPulse, o aplicație de campus făcută de studenți, a fost schimbată în {address}. "
                + "Codurile de conectare merg acum la acea adresă."
            : address => $"The email of your account on CampusPulse, a student-made campus app, was changed to {address}. Sign-in codes now go "
                + "to that address.";
        var ifNotYou = language == SignInLanguage.Ro
            ? "Dacă nu ai schimbat-o tu, răspunde la acest email și te ajutăm să-ți recuperezi contul."
            : "If you didn't change it, reply to this email and we'll help you get your account back.";
        return Notice(to, language == SignInLanguage.Ro ? "Adresa de email a contului tău CampusPulse a fost schimbată" : "Your CampusPulse email was changed",
            what, masked, ifNotYou, language);
    }

    /// <summary>
    /// The notice to an account's address that a second way to sign in was added (api#263): <paramref name="method"/>, that account's address,
    /// masked (null: not known). No code and the same one link as the code emails.
    /// </summary>
    public static EmailMessage SignInMethodAdded(string to, string? method, SignInLanguage language)
    {
        Func<string, string> what = language == SignInLanguage.Ro
            ? account => $"La contul tău din CampusPulse, o aplicație de campus făcută de studenți, a fost adăugată o nouă metodă de conectare: {account}."
            : account => $"A new way to sign in was added to your account on CampusPulse, a student-made campus app: {account}.";
        var ifNotYou = language == SignInLanguage.Ro
            ? "Dacă nu ai fost tu, elimină asocierea din profilul aplicației și deconectează celelalte dispozitive, sau răspunde la acest email și te ajutăm."
            : "If it wasn't you, unlink it in the app's profile and sign out other devices, or reply to this email and we'll help you.";
        return Notice(to, language == SignInLanguage.Ro ? "O metodă de conectare nouă la contul tău CampusPulse" : "A new way to sign in to your CampusPulse account",
            what, method is null ? language == SignInLanguage.Ro ? "un cont universitar" : "a university account" : Emails.Mask(method), ifNotYou, language);
    }

    /// <summary>A notice without a code: <paramref name="what"/> happened, naming <paramref name="account"/>, and what to do if it wasn't the owner.</summary>
    private static EmailMessage Notice(string to, string subject, Func<string, string> what, string account, string ifNotYou, SignInLanguage language) => new(
        to,
        subject,
        $"{what(account)}\n\n{ifNotYou}\n\nCampusPulse · {SiteUrl}\n",
        $"""
        <!DOCTYPE html>
        <html lang="{(language == SignInLanguage.Ro ? "ro" : "en")}"><head><meta charset="utf-8"><title>CampusPulse</title></head><body style="font-family:sans-serif">
        <p>{what(WebUtility.HtmlEncode(account))}</p>
        <p>{ifNotYou}</p>
        <p>CampusPulse · <a href="{SiteUrl}">campuspulse.thorsp.net</a></p>
        </body></html>
        """);

    private static EmailMessage Message(string to, string subject, string why, string label, string code, string footer, string lang) => new(
        to,
        subject,
        $"{why}\n\n{label}\n\n    {code}\n\n{footer}\n\nCampusPulse · {SiteUrl}\n",
        $"""
        <!DOCTYPE html>
        <html lang="{lang}"><head><meta charset="utf-8"><title>CampusPulse</title></head><body style="font-family:sans-serif">
        <p>{Escape(why)}</p>
        <p>{label}</p>
        <p style="font-size:32px;font-weight:bold;letter-spacing:6px">{code}</p>
        <p>{footer}</p>
        <p>CampusPulse · <a href="{SiteUrl}">campuspulse.thorsp.net</a></p>
        </body></html>
        """);

    /// <summary>The markup characters of a text that may hold an address (an address can contain <c>&amp;</c>); the
    /// letters stay as they are.</summary>
    private static string Escape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
