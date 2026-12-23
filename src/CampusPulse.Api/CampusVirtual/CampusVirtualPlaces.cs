using System.Globalization;
using System.Threading.RateLimiting;
using CampusPulse.Api.RateLimiting;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// How many Campus Virtual requests of one student run at once (CampusPulse-ro/api#163): <c>CampusVirtual:MaxReadsPerStudent</c>
/// screens' reads, <c>MaxActionsPerStudent</c> writes and quiz calls, <c>MaxDownloadsPerStudent</c> files, each kind on its own, so
/// a page that loads doesn't hold up a save. More wait for a place, in order (a screen asks for several things at once), at most
/// <see cref="Patience"/>; then 429 <c>rate-limited</c>. After authentication, so a student is counted by who they are; inside the
/// request's timeout.
/// </summary>
public sealed class CampusVirtualPlaces : IMiddleware, IDisposable
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private const int MaxWaiting = 200;
    private readonly PartitionedRateLimiter<HttpContext> _places;

    public CampusVirtualPlaces(IOptions<CampusVirtualOptions> options)
    {
        var settings = options.Value;
        _places = PartitionedRateLimiter.Create<HttpContext, string>(http => KindOf(http) is not { } kind || RateLimitSetup.ClientKey(http) is var who
            && !who.StartsWith(RateLimitSetup.UserPrefix, StringComparison.Ordinal)
                ? RateLimitPartition.GetNoLimiter("")
                : RateLimitPartition.GetConcurrencyLimiter($"{kind}:{RateLimitSetup.ClientKey(http)}", _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = kind switch
                    {
                        "download" => settings.MaxDownloadsPerStudent,
                        "action" => settings.MaxActionsPerStudent,
                        _ => settings.MaxReadsPerStudent,
                    },
                    QueueLimit = MaxWaiting,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                }));
    }

    private static string? KindOf(HttpContext http)
    {
        var path = http.Request.Path;
        if (!path.StartsWithSegments("/me/campus-virtual") && !path.StartsWithSegments("/campus-virtual"))
        {
            return null;
        }

        return http.GetEndpoint()?.Metadata.GetMetadata<CampusVirtualDownloadMetadata>() is not null ? "download"
            : CampusVirtualLaneMetadata.Of(http) == CampusVirtualLane.Action ? "action" : "read";
    }

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        patience.CancelAfter(Patience);
        RateLimitLease place;
        try
        {
            place = await _places.AcquireAsync(context, 1, patience.Token);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await RefuseAsync(context);
            return;
        }

        using (place)
        {
            if (place.IsAcquired)
            {
                await next(context);
            }
            else
            {
                await RefuseAsync(context);
            }
        }
    }

    private static async Task RefuseAsync(HttpContext context)
    {
        const int seconds = 5;
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        await context.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails =
            {
                Type = "rate-limited",
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too many requests",
                Detail = $"Too many Campus Virtual requests of this student are still running. Try again in {seconds} s (Retry-After).",
            },
        });
    }

    public void Dispose() => _places.Dispose();
}

/// <summary>On an endpoint that streams a Campus Virtual file.</summary>
public sealed record CampusVirtualDownloadMetadata;
