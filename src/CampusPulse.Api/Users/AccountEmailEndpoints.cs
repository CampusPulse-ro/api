using System.Security.Claims;
using CampusPulse.Api.Accounts;
using CampusPulse.Api.Accounts.Email;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Users;

/// <summary>Body of <c>POST /me/email/start</c>: the address to add, and the language of the email with the code
/// (default English).</summary>
public sealed record AddEmailStartRequest(string Email, SignInLanguage Language = SignInLanguage.En);

/// <summary>
/// Adding a verified email to an account that has none: one made with UPT whose address another account had, or one
/// that isn't a UPT address (CampusPulse-ro/api#65). Without one such an account can only sign in with UPT, so it can
/// never unlink it. The same code as email sign-in (<see cref="EmailCodes"/>): its rules and limits, one live code per
/// address. An account's email, once set, never changes.
/// </summary>
public static partial class AccountEmailEndpoints
{
    public static IEndpointRouteBuilder MapAccountEmail(this IEndpointRouteBuilder app)
    {
        var email = app.MapGroup("/me/email").RequireAuthorization().WithTags("Users");

        // Each start emails an address the caller names: the per-network email limit, as for /auth/email/start.
        email.MapPost("/start", Start)
            .RequireRateLimiting(RateLimitSetup.EmailStartPolicy)
            .WithName("StartAddEmail")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized);

        email.MapPost("/verify", Verify)
            .WithName("VerifyAddEmail")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    /// <summary>
    /// Emails a code to the address to add: 202. 400 <c>invalid-email</c>; 409 <c>email-already-verified</c> when the
    /// account has an email; 409 <c>email-in-use</c> when another account has this one (it would need merging, which
    /// isn't offered); 429 <c>too-many-codes</c> / 503 <c>email-unavailable</c> as for email sign-in.
    /// </summary>
    internal static async Task<Results<Accepted<EmailStartResponse>, ProblemHttpResult>> Start(AddEmailStartRequest request,
        ClaimsPrincipal principal, CampusPulseDbContext db, IEmailSender sender, TimeProvider time, HttpContext context,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (await RefusalAsync(db, user, request.Email, cancellationToken) is { } refused)
        {
            return refused;
        }

        return await EmailCodes.SendAsync(db, sender, Emails.Normalize(request.Email), request.Language, CodePurpose.AddEmail, time, context,
            loggers.CreateLogger(AuthEndpoints.LogCategory), cancellationToken) is { } notSent
            ? notSent
            : TypedResults.Accepted((string?)null, EmailCodes.Started);
    }

    /// <summary>
    /// Adds the address with the code emailed to it, and answers the account (200 <see cref="MeResponse"/>; also when this
    /// address was added already, so a retry is safe). 400 <c>invalid-code</c> / <c>code-burned</c> as for email sign-in,
    /// and the refusals of <see cref="Start"/>.
    /// </summary>
    internal static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> Verify(EmailVerifyRequest request, ClaimsPrincipal principal,
        CampusPulseDbContext db, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var user = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (Emails.IsValid(request.Email) && user.Email == Emails.Normalize(request.Email))
        {
            return TypedResults.Ok(await MeResponse.OfAsync(db, user, cancellationToken));
        }

        if (await RefusalAsync(db, user, request.Email, cancellationToken) is { } refused)
        {
            return refused;
        }

        var email = Emails.Normalize(request.Email);
        var logger = loggers.CreateLogger(AuthEndpoints.LogCategory);
        // The code's use and the new email commit together, so a double tap's other request, waiting on the code, finds
        // the address added (#71).
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await EmailCodes.CheckAsync(db, email, request.Code, CodePurpose.AddEmail, time.GetUtcNow(), logger, cancellationToken) is { } wrong)
        {
            await transaction.CommitAsync(cancellationToken); // the attempt counts
            db.ChangeTracker.Clear();
            var current = await Caller.Users(db, principal).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            return current?.Email == email ? TypedResults.Ok(await MeResponse.OfAsync(db, current, cancellationToken)) : wrong;
        }

        var account = await db.Users.SingleOrDefaultAsync(u => u.Id == user.Id, cancellationToken);
        if (account is null)
        {
            return MeEndpoint.NoAccount();
        }

        if (account.Email is not null && account.Email != email)
        {
            return EmailAlreadyVerified(); // another address was added at the same moment
        }

        account.VerifyEmail(email);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (SignIn.IsUniqueViolation(e))
        {
            return EmailInUse(); // another account got it at the same moment
        }

        LogEmailAdded(logger);
        return TypedResults.Ok(await MeResponse.OfAsync(db, account, cancellationToken));
    }

    private static async Task<ProblemHttpResult?> RefusalAsync(CampusPulseDbContext db, User user, string email,
        CancellationToken cancellationToken)
    {
        if (user.Email is not null)
        {
            return EmailAlreadyVerified();
        }

        if (!Emails.IsValid(email))
        {
            return EmailCodes.InvalidEmail();
        }

        // Another account's, not this one's: a double tap's other request may have just added it here (#71).
        var normalized = Emails.Normalize(email);
        return await db.Users.AnyAsync(u => u.Email == normalized && u.Id != user.Id, cancellationToken) ? EmailInUse() : null;
    }

    private static ProblemHttpResult EmailAlreadyVerified() => Problems.Of(StatusCodes.Status409Conflict, "email-already-verified",
        "This account has an email", "An account's verified email can't be changed.");

    private static ProblemHttpResult EmailInUse() => Problems.Of(StatusCodes.Status409Conflict, "email-in-use",
        "Another account has this email", "Another CampusPulse account signs in with this address. Use another one.");

    [LoggerMessage(EventId = 106, Level = LogLevel.Information, Message = "A verified email was added to an account")]
    private static partial void LogEmailAdded(ILogger logger);
}
