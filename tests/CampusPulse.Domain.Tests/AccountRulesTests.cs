using CampusPulse.Domain.Deadlines;
using CampusPulse.Domain.Users;

namespace CampusPulse.Domain.Tests;

public sealed class EmailSignInCodeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);

    // Marks of networks codes are asked for and tried from.
    private const string Home = "home", Campus = "campus", Mobile = "mobile";

    [Fact]
    public void A_code_is_six_digits_and_kept_only_as_a_salted_hash()
    {
        var row = new EmailSignInCode("Ana@Example.com");
        var code = EmailSignInCode.NewCode();

        row.Issue(code, Home, T0);

        Assert.Matches("^[0-9]{6}$", code);
        Assert.Equal("ana@example.com", row.Email);
        Assert.Equal((32, 16), (row.CodeHash!.Length, row.Salt!.Length));
        Assert.DoesNotContain(code, Convert.ToHexString(row.CodeHash), StringComparison.Ordinal);
        Assert.Equal(T0 + TimeSpan.FromMinutes(10), row.ExpiresAt);
    }

    [Fact]
    public void The_right_code_works_once()
    {
        var row = Issued("123456");

        Assert.Equal(CodeCheck.Accepted, row.Check("123456", Home, T0.AddMinutes(9)));
        Assert.Equal(CodeCheck.Invalid, row.Check("123456", Home, T0.AddMinutes(9)));
    }

    [Fact]
    public void An_expired_code_is_invalid() => Assert.Equal(CodeCheck.Invalid, Issued("123456").Check("123456", Home, T0.AddMinutes(10)));

    [Fact]
    public void Five_wrong_attempts_burn_the_code_even_for_the_right_one()
    {
        var row = Issued("123456");

        var results = Enumerable.Range(0, 5).Select(_ => row.Check("000000", Home, T0.AddMinutes(1))).ToList();

        Assert.Equal([CodeCheck.Invalid, CodeCheck.Invalid, CodeCheck.Invalid, CodeCheck.Invalid, CodeCheck.Burned], results);
        Assert.Equal(CodeCheck.Burned, row.Check("123456", Home, T0.AddMinutes(1)));
    }

    [Fact]
    public void A_new_code_replaces_the_last_and_resets_the_attempts()
    {
        var row = Issued("123456");
        row.Check("000000", Home, T0);

        row.Issue("654321", Home, T0.AddMinutes(1));

        Assert.Equal(0, row.Attempts);
        Assert.Equal(CodeCheck.Invalid, row.Check("123456", Home, T0.AddMinutes(2)));
        Assert.Equal(CodeCheck.Accepted, row.Check("654321", Home, T0.AddMinutes(2)));
    }

    [Fact]
    public void An_address_gets_three_codes_per_15_minutes()
    {
        var row = new EmailSignInCode("ana@example.com");
        foreach (var minute in new[] { 0, 1, 2 })
        {
            Assert.Null(row.SendRefusal(Home, T0.AddMinutes(minute)));
            row.Issue("111111", Home, T0.AddMinutes(minute));
        }

        Assert.Equal(TimeSpan.FromMinutes(12), row.SendRefusal(Home, T0.AddMinutes(3)));
        Assert.Null(row.SendRefusal(Home, T0.AddMinutes(15)));
    }

    [Fact]
    public void An_address_gets_ten_codes_a_day()
    {
        var row = new EmailSignInCode("ana@example.com");
        for (var i = 0; i < 10; i++)
        {
            row.Issue("111111", Home, T0.AddMinutes(20 * i));
        }

        var refusal = row.SendRefusal(Home, T0.AddMinutes(200));

        Assert.Equal(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(200), refusal);
        Assert.Null(row.SendRefusal(Home, T0.AddDays(1)));
    }

    /// <summary>What one network uses up, another still has, until the address's own limit for a day.</summary>
    [Fact]
    public void Codes_are_counted_per_network_with_a_daily_limit_for_the_address()
    {
        var row = new EmailSignInCode("ana@example.com");
        for (var i = 0; i < 10; i++)
        {
            row.Issue("111111", Campus, T0.AddMinutes(20 * i));
        }

        var now = T0.AddMinutes(200);
        Assert.Equal(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(200), row.SendRefusal(Campus, now));
        for (var i = 0; i < 3; i++)
        {
            Assert.Null(row.SendRefusal(Home, now));
            row.Issue("222222", Home, now);
        }

        Assert.Equal(TimeSpan.FromMinutes(15), row.SendRefusal(Home, now));
        Assert.Null(row.SendRefusal(Mobile, now));
        for (var i = 0; i < 7; i++)
        {
            row.Issue("333333", i < 3 ? Mobile : "another", now.AddMinutes(20));
        }

        Assert.Equal(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(230), row.SendRefusal("a fifth", now.AddMinutes(30))); // 20 in all
        Assert.Null(row.SendRefusal("a fifth", T0.AddDays(1)));
        Assert.Equal(row.Sends.Count, row.SendNetworks.Count);
    }

    /// <summary>Sends from before networks were kept count for the address, for no network.</summary>
    [Fact]
    public void Sends_without_a_network_count_for_the_address_only()
    {
        var row = new EmailSignInCode("ana@example.com");
        row.Sends.AddRange(Enumerable.Range(0, 10).Select(i => T0.AddMinutes(-i)).Order());

        Assert.Null(row.SendRefusal(Home, T0));
        row.Issue("111111", Home, T0);
        Assert.Equal((11, 11, Home), (row.Sends.Count, row.SendNetworks.Count, row.SendNetworks[^1]));
    }

    [Fact]
    public void Wrong_tries_burn_a_code_for_their_network_and_at_ten_for_all()
    {
        var row = Issued("123456");
        var campus = Enumerable.Range(0, 6).Select(_ => row.Check("000000", Campus, T0)).ToList();
        Assert.Equal([CodeCheck.Invalid, CodeCheck.Invalid, CodeCheck.Invalid, CodeCheck.Invalid, CodeCheck.Burned, CodeCheck.Burned], campus);
        Assert.Equal((CodeCheck.Burned, false), (row.Check("123456", Campus, T0), row.Matches("123456", Campus, T0)));
        Assert.True(row.Matches("123456", Home, T0));
        Assert.Equal(CodeCheck.Accepted, row.Check("123456", Home, T0));

        row.Issue("654321", Home, T0.AddMinutes(1));
        foreach (var network in new[] { Campus, Mobile })
        {
            for (var i = 0; i < 5; i++)
            {
                row.Check("000000", network, T0.AddMinutes(1));
            }
        }

        Assert.Equal(CodeCheck.Burned, row.Check("654321", Home, T0.AddMinutes(1)));
        Assert.Null(row.CodeHash);
    }

    [Fact]
    public void A_withdrawn_code_doesnt_count_and_doesnt_work()
    {
        var row = new EmailSignInCode("ana@example.com");
        var replaced = row.Issue("123456", Home, T0);

        row.Withdraw(T0, replaced);

        Assert.Empty(row.Sends);
        Assert.Equal(CodeCheck.Invalid, row.Check("123456", Home, T0.AddMinutes(1)));
    }

    /// <summary>A delivered email withdrawn with its pair (#81): its code stops working, its send still counts.</summary>
    [Fact]
    public void Withdrawing_a_delivered_code_keeps_its_send()
    {
        var row = Issued("123456");
        var replaced = row.Issue("654321", Home, T0.AddMinutes(2));

        row.Withdraw(T0.AddMinutes(2), replaced, delivered: true);

        Assert.Equal(2, row.Sends.Count);
        Assert.Equal(CodeCheck.Invalid, row.Check("654321", Home, T0.AddMinutes(3)));
        Assert.Equal(CodeCheck.Accepted, row.Check("123456", Home, T0.AddMinutes(3)));
    }

    [Fact]
    public void Withdrawing_a_resend_puts_the_earlier_code_back()
    {
        var row = Issued("123456");
        Assert.Equal(CodeCheck.Invalid, row.Check("000000", Home, T0.AddMinutes(1)));
        var replaced = row.Issue("654321", Home, T0.AddMinutes(2));

        row.Withdraw(T0.AddMinutes(2), replaced);

        Assert.Equal([T0], row.Sends);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(CodeCheck.Invalid, row.Check("654321", Home, T0.AddMinutes(3)));
        Assert.Equal(CodeCheck.Accepted, row.Check("123456", Home, T0.AddMinutes(3)));
    }

    private static EmailSignInCode Issued(string code)
    {
        var row = new EmailSignInCode("ana@example.com");
        row.Issue(code, Home, T0);
        return row;
    }
}

public sealed class RefreshTokenTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_token_is_256_random_bits_kept_as_its_hash_for_60_days()
    {
        var (row, token) = RefreshToken.Start(Guid.NewGuid(), "email", T0);

        Assert.Equal(43, token.Length);   // 32 bytes, base64url without padding
        Assert.Matches("^[A-Za-z0-9_-]+$", token);
        Assert.Equal(RefreshToken.HashOf(token), row.TokenHash);
        Assert.NotEqual(token, row.TokenHash);
        Assert.Equal(T0.AddDays(60), row.ExpiresAt);
        Assert.True(row.Usable(T0.AddDays(59)));
        Assert.False(row.Usable(T0.AddDays(60)));
    }

    [Fact]
    public void Rotating_revokes_the_token_and_gives_the_next_of_its_family()
    {
        var (row, _) = RefreshToken.Start(Guid.NewGuid(), "upt-microsoft", T0);

        var next = row.Rotate("next-token", T0.AddDays(1));

        Assert.False(row.Usable(T0.AddDays(1)));
        Assert.Equal(next.TokenHash, row.ReplacedByHash);
        Assert.Equal((row.FamilyId, row.UserId, "upt-microsoft"), (next.FamilyId, next.UserId, next.Method));
        Assert.Equal(RefreshToken.HashOf("next-token"), next.TokenHash);
        Assert.Equal(T0.AddDays(61), next.ExpiresAt);
    }

    [Fact]
    public void A_replaced_token_may_be_retried_while_its_replacement_was_never_received()
    {
        var (row, _) = RefreshToken.Start(Guid.NewGuid(), "email", T0);
        var next = row.Rotate("next-token", T0.AddDays(1));
        var other = RefreshToken.Start(row.UserId, "email", T0).Row;

        Assert.True(row.MayRetry(next, T0.AddDays(1).AddSeconds(59)));
        Assert.True(row.MayRetry(next, T0.AddDays(30)));                    // however long ago the answer got lost
        Assert.False(row.MayRetry(next, T0.AddDays(60)));                   // it expired itself
        Assert.False(row.MayRetry(null, T0.AddDays(1)));
        Assert.False(row.MayRetry(other, T0.AddDays(1)));                   // not its replacement

        next.Rotate("after-next", T0.AddDays(1).AddSeconds(45));            // the replacement was used
        Assert.False(row.MayRetry(next, T0.AddDays(1).AddSeconds(50)));
    }
}

public sealed class DeadlineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_deadline_is_trimmed_and_its_empty_parts_are_none()
    {
        var deadline = new Deadline(Guid.NewGuid(), "  Lab 3  ", " ", new DateTimeOffset(2026, 11, 30, 23, 59, 0, TimeSpan.FromHours(2)), "", T0);

        Assert.Equal(("Lab 3", (string?)null, (string?)null, false), (deadline.Title, deadline.Course, deadline.Notes, deadline.Done));
        Assert.Equal(TimeSpan.Zero, deadline.DueAt.Offset);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 21, 59, 0, TimeSpan.Zero), deadline.DueAt);
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("   ", null, null)]
    [InlineData(null, null, null)]
    public void A_title_is_required(string? title, string? course, string? notes) =>
        Assert.NotNull(Deadline.Problem(title, course, notes, T0));

    [Fact]
    public void Limits_are_200_200_and_2000()
    {
        Assert.Null(Deadline.Problem(new string('t', 200), new string('c', 200), new string('n', 2000), T0));
        Assert.NotNull(Deadline.Problem(new string('t', 201), null, null, T0));
        Assert.NotNull(Deadline.Problem("t", new string('c', 201), null, T0));
        Assert.NotNull(Deadline.Problem("t", null, new string('n', 2001), T0));
        Assert.Null(Deadline.Problem("t", null, null, Deadline.EarliestDue));
        Assert.NotNull(Deadline.Problem("t", null, null, default(DateTimeOffset)));
        Assert.Null(Deadline.Problem("t", null, null, null));                 // a kept due time isn't checked again
        Assert.NotNull(Deadline.Problem("t", null, null, Deadline.EarliestDue.AddTicks(-1)));
        Assert.NotNull(Deadline.Problem("t", null, null, Deadline.LatestDue));
        Assert.Throws<ArgumentException>(() => new Deadline(Guid.NewGuid(), "t", null, default, null, T0));
    }
}
