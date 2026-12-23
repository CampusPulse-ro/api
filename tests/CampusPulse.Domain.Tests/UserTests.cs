using CampusPulse.Domain.Users;

namespace CampusPulse.Domain.Tests;

public sealed class UserTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 14, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_email_account_has_its_normalized_address_and_its_local_part_as_name()
    {
        var user = User.FromEmail(" Ana.Pop@Example.COM ", T0);

        Assert.Equal(("ana.pop@example.com", "ana.pop", (string?)null), (user.Email, user.DisplayName, user.EntraObjectId));
        Assert.Equal("ana.pop@example.com", user.LegacyEmail);
        Assert.Equal((T0, T0), (user.CreatedAt, user.LastSeenAt));
    }

    [Fact]
    public void A_UPT_account_keeps_its_oid_for_the_previous_release_and_may_have_no_email()
    {
        var user = User.FromUpt("oid-1", null, " Ana Pop ", T0);

        Assert.Equal(("oid-1", (string?)null, "Ana Pop"), (user.EntraObjectId, user.Email, user.DisplayName));
        Assert.Equal("", user.LegacyEmail);   // the previous release reads a non-null string
        user.UnlinkUpt();
        Assert.Null(user.EntraObjectId);
    }

    [Fact]
    public void Verifying_sets_an_email_once_and_never_replaces_it()
    {
        var user = User.FromUpt("oid-1", null, "Ana", T0);

        user.VerifyEmail("Ana@Student.upt.ro");
        user.VerifyEmail("other@example.com");

        Assert.Equal(("ana@student.upt.ro", "ana@student.upt.ro"), (user.Email, user.LegacyEmail));
    }

    /// <summary>A name made from the old address follows the new one (#81); a real name stays.</summary>
    [Fact]
    public void A_change_renames_only_a_name_made_from_the_old_address()
    {
        var byEmail = User.FromEmail("ana.pop+old@example.com", T0);
        var byUpt = User.FromUpt("oid-1", "ana@student.upt.ro", "Ana Pop", T0);
        var renamed = User.FromEmail("ana@example.com", T0);
        renamed.Seen("Ana Pop", T0.AddMinutes(1)); // the Microsoft name, after linking UPT

        foreach (var user in new[] { byEmail, byUpt, renamed })
        {
            user.ChangeEmail("Ana.Pop@Gmail.com", T0);
        }

        Assert.Equal(("ana.pop", "Ana Pop", "Ana Pop"), (byEmail.DisplayName, byUpt.DisplayName, renamed.DisplayName));
    }

    /// <summary>Only a change replaces it (#75), normalized, with the previous release's column in step.</summary>
    [Fact]
    public void Changing_replaces_the_email_and_the_legacy_column()
    {
        var user = User.FromUpt("oid-1", "ana@student.upt.ro", "Ana", T0);

        user.ChangeEmail(" Ana.Pop@Gmail.com ", T0);

        Assert.Equal(("ana.pop@gmail.com", "ana.pop@gmail.com", "oid-1"), (user.Email, user.LegacyEmail, user.EntraObjectId));
    }

    /// <summary>For two weeks after a change the account remembers the address it had before the first of them; back to it,
    /// nothing is recent (api#151).</summary>
    [Fact]
    public void A_recent_change_keeps_the_address_before_it()
    {
        var user = User.FromUpt("oid-1", "ana@student.upt.ro", "Ana", T0);
        Assert.False(user.EmailRecentlyChanged(T0));

        user.ChangeEmail("first@example.com", T0);
        user.ChangeEmail("second@example.com", T0.AddDays(5));
        Assert.Equal("ana@student.upt.ro", user.EarlierEmail);
        Assert.True(user.EmailRecentlyChanged(T0.AddDays(18))); // two weeks from the latest
        Assert.False(user.EmailRecentlyChanged(T0.AddDays(19)));

        user.ChangeEmail("third@example.com", T0.AddDays(30));
        Assert.Equal("second@example.com", user.EarlierEmail);
        user.ChangeEmail("second@example.com", T0.AddDays(31));
        Assert.Equal((null, false), (user.EarlierEmail, user.EmailRecentlyChanged(T0.AddDays(31))));
    }

    [Fact]
    public void An_added_email_keeps_the_UPT_address_as_the_earlier_one()
    {
        var other = User.FromUpt("oid-1", null, "Ana", T0);
        other.AddEmail("ana@example.com", "Ana@student.upt.ro", T0);
        Assert.Equal(("ana@example.com", "ana@student.upt.ro", true), (other.Email, other.EarlierEmail, other.EmailRecentlyChanged(T0)));

        var own = User.FromUpt("oid-2", null, "Ana", T0);
        own.AddEmail("ana@student.upt.ro", "ana@student.upt.ro", T0);
        Assert.False(own.EmailRecentlyChanged(T0));

        var none = User.FromUpt("oid-3", null, "Ana", T0);
        none.AddEmail("ana@example.com", null, T0);
        Assert.Equal((null, true), (none.EarlierEmail, none.EmailRecentlyChanged(T0)));
    }

    [Fact]
    public void A_UPT_link_stands_for_the_owner_when_it_made_the_account_has_its_address_or_is_two_weeks_old()
    {
        static UserIdentity Link(User user, string email, DateTimeOffset at) => new(user.Id, UserIdentity.UptMicrosoft, "oid-1", email, at);
        var byUpt = User.FromUpt("oid-1", "ana@student.upt.ro", "Ana", T0);
        var byEmail = User.FromEmail("ana@example.com", T0);
        var byUptAddress = User.FromEmail("ana@student.upt.ro", T0);
        var later = T0.AddDays(1);

        Assert.True(Link(byUpt, "ana@student.upt.ro", T0).StandsForOwner(byUpt, later));
        Assert.True(Link(byUptAddress, "ana@student.upt.ro", later).StandsForOwner(byUptAddress, later));
        Assert.False(Link(byEmail, "ana@student.upt.ro", later).StandsForOwner(byEmail, later));
        Assert.False(Link(byEmail, "ana@student.upt.ro", later).StandsForOwner(byEmail, later.AddDays(13)));
        Assert.True(Link(byEmail, "ana@student.upt.ro", later).StandsForOwner(byEmail, later.AddDays(14)));
    }

    [Theory]
    [InlineData("ana@student.upt.ro", true)]
    [InlineData("prof@upt.ro", true)]
    [InlineData("x@cs.upt.ro", true)]
    [InlineData("ana@notupt.ro", false)]
    [InlineData("ana@upt.ro.example.com", false)]
    [InlineData("ana@gmail.com", false)]
    public void Only_UPT_domains_count_as_UPT_addresses(string email, bool upt) => Assert.Equal(upt, Emails.IsUpt(email));

    [Fact]
    public void Seen_saves_at_most_every_five_minutes_unless_the_name_changed()
    {
        var user = User.FromUpt("oid-1", "ana@student.upt.ro", "Ana", T0);

        Assert.False(user.Seen("Ana", T0.AddMinutes(4)));
        Assert.True(user.Seen(null, T0.AddMinutes(5)));
        Assert.True(user.Seen("Ana Pop", T0.AddMinutes(6)));
        Assert.Equal("Ana Pop", user.DisplayName);
        Assert.False(user.Seen("  ", T0.AddMinutes(7)));
        Assert.Equal("Ana Pop", user.DisplayName);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void A_UPT_account_needs_an_oid(string oid) =>
        Assert.Throws<ArgumentException>(() => User.FromUpt(oid, null, "A", T0));

    [Theory]
    [InlineData("ana@student.upt.ro", true)]
    [InlineData(" Ana@Example.com ", true)]
    [InlineData("a.b+tag@sub.example.ro", true)]
    [InlineData("ana", false)]
    [InlineData("ana@", false)]
    [InlineData("@example.com", false)]
    [InlineData("ana@example", false)]
    [InlineData("ana@@example.com", false)]
    [InlineData("Ana <ana@example.com>", false)]
    [InlineData("ana@exa mple.com", false)]
    [InlineData("ana@example.com.", false)]
    [InlineData(null, false)]
    public void Only_plain_addresses_are_emails(string? email, bool valid) => Assert.Equal(valid, Emails.IsValid(email));

    [Fact]
    public void An_address_longer_than_254_is_refused() =>
        Assert.False(Emails.IsValid(new string('a', 245) + "@example.com"));
}
