namespace CampusPulse.Api.Accounts.Email;

/// <summary>The language of the sign-in email: the app's.</summary>
public enum SignInLanguage
{
    En,
    Ro,
}

/// <summary>What a code is for: signing in by email, reconnecting UPT to the account, or adding this address to an
/// account. The email says which, so nobody gets a "sign-in code" they didn't ask to sign in with.</summary>
public enum CodePurpose
{
    SignIn,
    ReconnectUpt,
    AddEmail,
}

/// <summary>The code email: what it's for, the code large, that it expires in 10 minutes, and to ignore it when it wasn't
/// asked for. No links (nothing to phish with).</summary>
public static class SignInEmail
{
    public static EmailMessage Compose(string to, string code, SignInLanguage language, CodePurpose purpose = CodePurpose.SignIn) =>
        language == SignInLanguage.Ro
            ? Message(to, $"Codul tău CampusPulse: {code}", purpose switch
            {
                CodePurpose.ReconnectUpt => "Codul pentru a reconecta contul UPT la contul tău CampusPulse este:",
                CodePurpose.AddEmail => "Codul pentru a adăuga această adresă la contul tău CampusPulse este:",
                _ => "Codul tău de conectare la CampusPulse este:",
            }, code, "Codul expiră în 10 minute. Dacă nu l-ai cerut tu, ignoră acest email.", "ro")
            : Message(to, $"Your CampusPulse code: {code}", purpose switch
            {
                CodePurpose.ReconnectUpt => "Your code to reconnect your UPT account to your CampusPulse account is:",
                CodePurpose.AddEmail => "Your code to add this address to your CampusPulse account is:",
                _ => "Your CampusPulse sign-in code is:",
            }, code, "It expires in 10 minutes. If you didn't ask for this, ignore this email.", "en");

    private static EmailMessage Message(string to, string subject, string intro, string code, string footer, string lang) => new(
        to,
        subject,
        $"{intro}\n\n    {code}\n\n{footer}\n",
        $"""
        <!DOCTYPE html>
        <html lang="{lang}"><head><meta charset="utf-8"><title>CampusPulse</title></head><body style="font-family:sans-serif">
        <p>{intro}</p>
        <p style="font-size:32px;font-weight:bold;letter-spacing:6px">{code}</p>
        <p>{footer}</p>
        </body></html>
        """);
}
