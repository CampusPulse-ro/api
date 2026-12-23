using System.Data.Common;
using System.Security.Claims;
using CampusPulse.Domain.Users;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace CampusPulse.Api.Auth;

/// <summary>
/// Notes that a client has the refresh token it was handed (<see cref="RefreshToken.ReceivedAt"/>): the first time the access
/// token that came with it is used. Until then a refresh whose answer got lost can be asked for again, whenever the app is
/// next opened; from then on the token before it counts as a copy. One write per refresh: what was noted is remembered here
/// for as long as the access token lives.
/// </summary>
public sealed partial class SessionReceipts(IMemoryCache cache, TimeProvider time, ILogger<SessionReceipts> logger)
{
    private static readonly TimeSpan Remembered = CampusPulseTokens.AccessTokenLifetime + TimeSpan.FromMinutes(2);

    public async Task NoteAsync(IServiceProvider services, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (CampusPulseTokens.RefreshTokenOf(principal) is not { } hash || cache.TryGetValue((nameof(SessionReceipts), hash), out _))
        {
            return;
        }

        var now = time.GetUtcNow();
        try
        {
            await services.GetRequiredService<CampusPulseDbContext>().RefreshTokens.Where(t => t.TokenHash == hash && t.ReceivedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.ReceivedAt, now), cancellationToken);
            cache.Set((nameof(SessionReceipts), hash), true, Remembered);
        }
        catch (Exception e) when (e is DbException or InvalidOperationException or TimeoutException)
        {
            // The request goes on; the next one notes it.
            LogNotNoted(logger, e);
        }
    }

    [LoggerMessage(EventId = 121, Level = LogLevel.Warning, Message = "Couldn't note that a client has its refresh token")]
    private static partial void LogNotNoted(ILogger logger, Exception exception);
}
