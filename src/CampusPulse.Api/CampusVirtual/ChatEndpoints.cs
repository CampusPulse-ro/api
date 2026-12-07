using System.Security.Claims;
using CampusPulse.Api.Http;
using CampusPulse.Api.RateLimiting;
using CampusPulse.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Messages and people through the API (CampusPulse-ro/api#86; <see cref="CampusVirtualChat"/>). Errors as the other
/// Campus Virtual endpoints; 404 for a conversation or person the student can't see; a write Moodle wouldn't take now 409
/// <c>campus-virtual-not-allowed</c>; an empty or too long message 400 (<c>empty</c>, <c>tooLong</c>: 4096 bytes).
/// </summary>
public static class ChatEndpoints
{
    public const int MaxPage = 500;

    public static IEndpointRouteBuilder MapCampusVirtualChat(this IEndpointRouteBuilder app)
    {
        var cv = app.MapGroup("/me/campus-virtual").RequireAuthorization().RequireRateLimiting(RateLimitSetup.CampusVirtualPolicy)
            .WithTags("CampusVirtual");

        cv.MapGet("/conversations", Conversations).WithName("GetCampusVirtualConversations").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPost("/conversations", Start).WithName("StartCampusVirtualConversation").WithWrites();
        cv.MapGet("/conversations/{conversationId:long}", Conversation).WithName("GetCampusVirtualConversation")
            .WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPost("/conversations/{conversationId:long}/messages", Send).WithName("SendCampusVirtualMessage").WithWrites();
        cv.MapPost("/conversations/{conversationId:long}/read", MarkRead).WithName("MarkCampusVirtualConversationRead").WithWrites();
        cv.MapPut("/conversations/{conversationId:long}/star", (long conversationId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.StarAsync(open, conversationId, true, cancellationToken), cancellationToken))
            .WithName("StarCampusVirtualConversation").WithWrites();
        cv.MapDelete("/conversations/{conversationId:long}/star", (long conversationId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.StarAsync(open, conversationId, false, cancellationToken), cancellationToken))
            .WithName("UnstarCampusVirtualConversation").WithWrites();
        cv.MapPut("/conversations/{conversationId:long}/mute", (long conversationId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.MuteAsync(open, conversationId, true, cancellationToken), cancellationToken))
            .WithName("MuteCampusVirtualConversation").WithWrites();
        cv.MapDelete("/conversations/{conversationId:long}/mute", (long conversationId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.MuteAsync(open, conversationId, false, cancellationToken), cancellationToken))
            .WithName("UnmuteCampusVirtualConversation").WithWrites();
        cv.MapDelete("/conversations/{conversationId:long}", Delete).WithName("DeleteCampusVirtualConversation").WithWrites();

        cv.MapGet("/people", People).WithName("SearchCampusVirtualPeople").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapGet("/people/{userId:long}", Person).WithName("GetCampusVirtualPerson").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPut("/people/{userId:long}/block", (long userId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.BlockAsync(open, userId, true, cancellationToken), cancellationToken))
            .WithName("BlockCampusVirtualPerson").WithWrites();
        cv.MapDelete("/people/{userId:long}/block", (long userId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.BlockAsync(open, userId, false, cancellationToken), cancellationToken))
            .WithName("UnblockCampusVirtualPerson").WithWrites();
        cv.MapGet("/contacts", (ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
                CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers, CancellationToken cancellationToken) =>
                Use(principal, db, configuration, connections, loggers, open => chat.ContactsAsync(open, cancellationToken), cancellationToken))
            .WithName("GetCampusVirtualContacts").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapGet("/contact-requests", (ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration,
                CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers, CancellationToken cancellationToken) =>
                Use(principal, db, configuration, connections, loggers, open => chat.RequestsAsync(open, cancellationToken), cancellationToken))
            .WithName("GetCampusVirtualContactRequests").WithHttpCaching(HttpCacheScope.PerStudent).WithReads();
        cv.MapPost("/contact-requests", (ChatContactRequestBody request, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Chats.MoodleId(request.UserId) is { } userId
                    ? Use(principal, db, configuration, connections, loggers, open => chat.RequestContactAsync(open, userId, cancellationToken),
                        cancellationToken)
                    : Task.FromResult<Results<Ok<ChatPersonDetail>, ProblemHttpResult>>(NoPerson()))
            .WithName("RequestCampusVirtualContact").WithWrites();
        cv.MapPost("/contact-requests/{userId:long}/accept", (long userId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.AnswerRequestAsync(open, userId, true, cancellationToken), cancellationToken))
            .WithName("AcceptCampusVirtualContactRequest").WithWrites();
        cv.MapPost("/contact-requests/{userId:long}/decline", (long userId, ClaimsPrincipal principal, CampusPulseDbContext db,
                CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
                CancellationToken cancellationToken) => Use(principal, db, configuration, connections, loggers,
                open => chat.AnswerRequestAsync(open, userId, false, cancellationToken), cancellationToken))
            .WithName("DeclineCampusVirtualContactRequest").WithWrites();
        return app;
    }

    /// <summary>Runs a chat call with the student's connection; a write the API didn't send is a problem.</summary>
    internal static Task<Results<Ok<T>, ProblemHttpResult>> Use<T>(ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, ILoggerFactory loggers, Func<OpenConnection, Task<T>> work,
        CancellationToken cancellationToken) =>
        CampusVirtualEndpoints.UseAsync<T>(principal, db, configuration, connections, loggers, async open =>
        {
            try
            {
                return TypedResults.Ok(await work(open));
            }
            catch (ChatRefusedException e)
            {
                return e.Input is { } input ? CampusVirtualProblems.InvalidInput([input]) : CampusVirtualProblems.NotAllowed(e.Reason);
            }
            catch (ChatStaffNotBlockableException)
            {
                return CampusVirtualProblems.CannotBlockStaff();
            }
        }, cancellationToken);

    private static ProblemHttpResult NoPerson() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such person",
        detail: "userId isn't a Campus Virtual user id.");

    /// <summary>The student's conversations, 50 a page (<c>page</c> from 0), the latest activity first: <c>filter</c>
    /// <c>unread</c> (within the page) or <c>starred</c>, <c>kind</c> <c>private</c>, <c>group</c> or <c>self</c>; with the
    /// unread counts (the Messages badge).</summary>
    internal static Task<Results<Ok<ChatConversationPage>, ProblemHttpResult>> Conversations(string? filter, ChatConversationKind? kind, int? page,
        ClaimsPrincipal principal, CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections,
        CampusVirtualChat chat, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (filter is not (null or "all" or "unread" or "starred") || page is < 0 or > MaxPage)
        {
            return Task.FromResult<Results<Ok<ChatConversationPage>, ProblemHttpResult>>(TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Not a list", detail: $"filter is all, unread or starred; page is 0 to {MaxPage}."));
        }

        return Use(principal, db, configuration, connections, loggers, open => chat.ConversationsAsync(open, filter, kind, page ?? 0, cancellationToken),
            cancellationToken);
    }

    /// <summary>A conversation and 20 of its messages, oldest first (<c>page</c> 0 the latest; 1 the 20 before…). Opening
    /// a conversation marks it read on Campus Virtual: clients call <c>POST …/read</c> when they show it.</summary>
    internal static Task<Results<Ok<ChatConversationDetail>, ProblemHttpResult>> Conversation(long conversationId, int? page, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        page is < 0 or > MaxPage
            ? Task.FromResult<Results<Ok<ChatConversationDetail>, ProblemHttpResult>>(TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Not a page", detail: $"page is 0 to {MaxPage}."))
            : Use(principal, db, configuration, connections, loggers, open => chat.DetailAsync(open, conversationId, page ?? 0, cancellationToken),
                cancellationToken);

    /// <summary>Sends a message (plain text), with no confirmation in the clients: the Send button names the recipient.
    /// Answers the conversation's latest page.</summary>
    internal static Task<Results<Ok<ChatConversationDetail>, ProblemHttpResult>> Send(long conversationId, ChatSend request, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        Use(principal, db, configuration, connections, loggers, open => chat.SendAsync(open, conversationId, request.Text, cancellationToken),
            cancellationToken);

    /// <summary>The first message to a person: makes the private conversation (or adds to the one there is).</summary>
    internal static Task<Results<Ok<ChatConversationDetail>, ProblemHttpResult>> Start(ChatStart request, ClaimsPrincipal principal,
        CampusPulseDbContext db, CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat,
        ILoggerFactory loggers, CancellationToken cancellationToken) =>
        Chats.MoodleId(request.UserId) is { } userId
            ? Use(principal, db, configuration, connections, loggers, open => chat.StartAsync(open, userId, request.Text, cancellationToken),
                cancellationToken)
            : Task.FromResult<Results<Ok<ChatConversationDetail>, ProblemHttpResult>>(NoPerson());

    /// <summary>Marks the conversation read on Campus Virtual (opening it does, Sebastian's decision).</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> MarkRead(long conversationId, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var result = await Use(principal, db, configuration, connections, loggers, async open =>
        {
            await chat.MarkReadAsync(open, conversationId, cancellationToken);
            // The Messages badge (GET /me/campus-virtual/unread) follows at once, not at the next poll.
            await NotificationEndpoints.SetUnreadMessagesAsync(db, open.Session.UserId, (await chat.UnreadCountsAsync(open, cancellationToken)).Total,
                cancellationToken);
            return true;
        }, cancellationToken);
        return result.Result is ProblemHttpResult problem ? problem : TypedResults.NoContent();
    }

    /// <summary>Deletes the conversation for the student only (the others keep their copy; clients confirm twice).</summary>
    internal static async Task<Results<NoContent, ProblemHttpResult>> Delete(long conversationId, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var result = await Use(principal, db, configuration, connections, loggers, async open =>
        {
            await chat.DeleteAsync(open, conversationId, cancellationToken);
            return true;
        }, cancellationToken);
        return result.Result is ProblemHttpResult problem ? problem : TypedResults.NoContent();
    }

    /// <summary>People who share a course with the student, by name (<c>q</c>, 2 to 100 characters), teaching staff
    /// first.</summary>
    internal static Task<Results<Ok<ChatPeople>, ProblemHttpResult>> People(string? q, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        q?.Trim() is not { Length: >= 2 and <= 100 } query
            ? Task.FromResult<Results<Ok<ChatPeople>, ProblemHttpResult>>(TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Not a search", detail: "q is 2 to 100 characters."))
            : Use(principal, db, configuration, connections, loggers, open => chat.SearchAsync(open, query, cancellationToken), cancellationToken);

    /// <summary>A person's card: messaging state, shared courses, the email where one can be found, the conversation.</summary>
    internal static Task<Results<Ok<ChatPersonDetail>, ProblemHttpResult>> Person(long userId, ClaimsPrincipal principal, CampusPulseDbContext db,
        CampusVirtualConfiguration configuration, CampusVirtualConnections connections, CampusVirtualChat chat, ILoggerFactory loggers,
        CancellationToken cancellationToken) =>
        Use(principal, db, configuration, connections, loggers, open => chat.PersonAsync(open, userId, cancellationToken), cancellationToken);
}

/// <summary>A contact request to send: the person's id.</summary>
public sealed record ChatContactRequestBody(string UserId);
