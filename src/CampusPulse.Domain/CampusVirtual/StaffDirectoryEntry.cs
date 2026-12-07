namespace CampusPulse.Domain.CampusVirtual;

/// <summary>
/// One teacher of a UPT department's public staff page (CampusPulse-ro/api#86): the name and work email the department
/// publishes, and where. Read weekly from those pages, so a teacher's card can show the address without a call per tap
/// (Sebastian's decision, 2026-12-07). <see cref="NameKey"/> is the name normalised for matching (no diacritics, titles
/// or order). Belongs to no student; a source's rows are replaced at each refresh.
/// </summary>
public sealed class StaffDirectoryEntry
{
    public const int SourceMaxLength = 16;
    public const int NameMaxLength = 255;
    public const int EmailMaxLength = 254;
    public const int PageUrlMaxLength = 500;

    private StaffDirectoryEntry()
    {
    }

    public StaffDirectoryEntry(string source, string name, string nameKey, string email, string pageUrl, DateTimeOffset fetchedAt)
    {
        Id = Guid.CreateVersion7(fetchedAt);
        Source = source;
        Name = name.Length <= NameMaxLength ? name : name[..NameMaxLength];
        NameKey = nameKey.Length <= NameMaxLength ? nameKey : nameKey[..NameMaxLength];
        Email = email;
        PageUrl = pageUrl;
        FetchedAt = fetchedAt;
    }

    public Guid Id { get; private set; }

    /// <summary>The page set it was read from: <c>cs</c> (cs.upt.ro) or <c>aut</c> (aut.upt.ro).</summary>
    public string Source { get; private set; } = "";

    /// <summary>The name as the page writes it.</summary>
    public string Name { get; private set; } = "";

    public string NameKey { get; private set; } = "";

    public string Email { get; private set; } = "";

    /// <summary>The teacher's own page on the site, or the list they were found on.</summary>
    public string PageUrl { get; private set; } = "";

    public DateTimeOffset FetchedAt { get; private set; }
}
