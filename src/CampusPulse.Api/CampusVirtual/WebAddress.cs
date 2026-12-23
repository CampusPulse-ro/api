namespace CampusPulse.Api.CampusVirtual;

/// <summary>An address from Campus Virtual that goes out as a link of its own (a link item, a deadline, a notification, a database's
/// address field): a web page's, <c>http</c> or <c>https</c>. People type these, and an app opens what it is given; anything else goes
/// out without an address (api#239).</summary>
public static class WebAddress
{
    /// <summary><paramref name="address"/> without the spaces around it, or null when it isn't a web page's.</summary>
    public static string? Of(string? address) => Parse(address) is null ? null : address!.Trim();

    public static Uri? Parse(string? address) =>
        Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 ? uri : null;
}
