using System.Data.Common;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>
/// Two identical UPT links at the same moment (#71), with the interleaving forced: one request is held just before one
/// of its reads until the other has linked and committed. Under READ COMMITTED each query sees the latest commits, so
/// the held request's earlier reads are from before the link and its later ones from after it. Whichever read it is held
/// before, its own link is a 200, never a 409.
/// </summary>
public sealed class LinkRaceTests(PostgresAppFactory factory) : IClassFixture<PostgresAppFactory>
{
    /// <summary>Holds the first command, once armed, that <paramref name="matches"/>, until released.</summary>
    private sealed class HoldOneRead(Func<string, bool> matches) : DbCommandInterceptor
    {
        private int _armed;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText) && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    /// <summary>
    /// Holds the first request that used a code (once armed) at its next read of <c>users</c>: after the code's use and
    /// before its change commits, with the code row still locked in its transaction. Says when a second request reads
    /// the code.
    /// </summary>
    private sealed class HoldAfterCodeUse : DbCommandInterceptor
    {
        private readonly ConditionalWeakTable<DbContext, object> _readTheCode = [];
        private int _armed;
        private int _readers;
        private int _holding;

        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondReader { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 0 || eventData.Context is not { } context)
            {
                return result;
            }

            if (Reads(command.CommandText, "email_sign_in_codes"))
            {
                if (_readTheCode.TryAdd(context, new object()) && Interlocked.Increment(ref _readers) == 2)
                {
                    SecondReader.TrySetResult();
                }
            }
            else if (Reads(command.CommandText, "users") && _readTheCode.TryGetValue(context, out _)
                && Interlocked.CompareExchange(ref _holding, 1, 0) == 0)
            {
                Held.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    /// <summary>True once a session of this test database waits on a lock (the second request on the code row).</summary>
    private async Task<bool> SomeoneWaitsOnALockAsync()
    {
        await using var db = factory.CreateDbContext();
        for (var i = 0; i < 200; i++)
        {
            if (await db.Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
                .SingleAsync() > 0)
            {
                return true;
            }

            await Task.Delay(25);
        }

        return false;
    }

    private static bool Reads(string sql, string table) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && sql.Contains($"FROM {table}", StringComparison.Ordinal);

    /// <summary>"Which UPT account does this account have": filtered by account and provider, not by the UPT account.</summary>
    private static bool AccountsUptRead(string sql) =>
        Reads(sql, "user_identities") && sql.Contains("user_id =", StringComparison.Ordinal) && sql.Contains("provider =", StringComparison.Ordinal)
        && !sql.Contains("subject =", StringComparison.Ordinal);

    /// <summary>"Which account has this UPT account": filtered by the UPT account, not by account.</summary>
    private static bool UptOwnerRead(string sql) =>
        Reads(sql, "user_identities") && sql.Contains("subject =", StringComparison.Ordinal) && !sql.Contains("user_id =", StringComparison.Ordinal);

    [PostgresTheory]
    [InlineData("account's UPT identity")]
    [InlineData("UPT account's owner")]
    public async Task A_link_another_request_commits_between_two_reads_is_still_a_200(string heldBefore)
    {
        var hold = new HoldOneRead(heldBefore == "UPT account's owner" ? UptOwnerRead : AccountsUptRead);
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var oid = "oid-" + Guid.NewGuid().ToString("N");
        var account = await app.SignInByEmail(AccountsApp.NewEmail());
        hold.Arm();

        var held = app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: oid) }, account.AccessToken);
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var winner = await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: oid) }, account.AccessToken);
        hold.Release.SetResult();
        var late = await held;

        var lateBody = await late.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, winner.StatusCode);
        Assert.True(late.StatusCode == HttpStatusCode.OK, $"held before the {heldBefore}: {(int)late.StatusCode} {lateBody}");
        Assert.True(JsonDocument.Parse(lateBody).RootElement.GetProperty("uptLinked").GetBoolean());
        await using var db = factory.CreateDbContext();
        Assert.Equal(oid, Assert.Single(await db.UserIdentities.Where(i => i.UserId == account.User.Id).ToListAsync()).Subject);
    }

    /// <summary>The same code sent twice at once to add an email (#71): the held request finds the code used, but the
    /// address added by the other one, and answers 200 as well.</summary>
    [PostgresFact]
    public async Task Adding_an_email_twice_at_once_is_a_200_for_both()
    {
        var hold = new HoldOneRead(sql => Reads(sql, "email_sign_in_codes"));
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var account = await app.SignInWithUpt("oid-" + Guid.NewGuid().ToString("N"), email: null);
        var email = AccountsApp.NewEmail();
        await app.Post("/me/email/start", new { email }, account.AccessToken);
        var code = app.Email.CodeFor(email);
        hold.Arm();

        var held = app.Post("/me/email/verify", new { email, code }, account.AccessToken);
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var winner = await app.Post("/me/email/verify", new { email, code }, account.AccessToken);
        hold.Release.SetResult();
        var late = await held;

        var lateBody = await late.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, winner.StatusCode);
        Assert.True(late.StatusCode == HttpStatusCode.OK, $"{(int)late.StatusCode} {lateBody}");
        Assert.Equal(email, JsonDocument.Parse(lateBody).RootElement.GetProperty("email").GetString());
    }

    /// <summary>The same reconnect code sent twice at once (#71): the held request finds the code used, but UPT linked back
    /// to the account, and signs in as it as well.</summary>
    [PostgresFact]
    public async Task Reconnecting_twice_at_once_signs_in_both()
    {
        var hold = new HoldOneRead(sql => Reads(sql, "email_sign_in_codes"));
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var oid = "oid-" + Guid.NewGuid().ToString("N");
        var account = await app.SignInByEmail(AccountsApp.NewEmail());
        await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: oid) }, account.AccessToken);
        await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken);
        await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(oid: oid) });
        var code = app.Email.CodeFor(account.User.Email!);
        hold.Arm();

        var held = app.Post("/auth/microsoft/reconnect/verify", new { accessToken = TestAuth.Token(oid: oid), code });
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var winner = await AccountsApp.Tokens(await app.Post("/auth/microsoft/reconnect/verify", new { accessToken = TestAuth.Token(oid: oid), code }));
        hold.Release.SetResult();
        var late = await AccountsApp.Tokens(await held);

        Assert.Equal((account.User.Id, account.User.Id), (winner.User.Id, late.User.Id));
        Assert.True(late.User.UptLinked);
    }

    /// <summary>The usual double tap (#71): the second request arrives while the first holds the code it has just used and
    /// hasn't added the address yet. It waits on the code, then finds the address added: 200 for both.</summary>
    [PostgresFact]
    public async Task Adding_an_email_while_the_first_request_holds_the_code_is_a_200_for_both()
    {
        var hold = new HoldAfterCodeUse();
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var account = await app.SignInWithUpt("oid-" + Guid.NewGuid().ToString("N"), email: null);
        var email = AccountsApp.NewEmail();
        await app.Post("/me/email/start", new { email }, account.AccessToken);
        var code = app.Email.CodeFor(email);
        hold.Arm();

        var first = app.Post("/me/email/verify", new { email, code }, account.AccessToken);
        await hold.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = app.Post("/me/email/verify", new { email, code }, account.AccessToken);
        await hold.SecondReader.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waited = await SomeoneWaitsOnALockAsync();
        hold.Release.SetResult();
        var answers = await Task.WhenAll(first, second);

        Assert.True(waited, "the second request should wait for the code the first one holds");
        foreach (var answer in answers)
        {
            var body = await answer.Content.ReadAsStringAsync();
            Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode} {body}");
            Assert.Equal(email, JsonDocument.Parse(body).RootElement.GetProperty("email").GetString());
        }
    }

    /// <summary>The same for reconnecting: the second request waits on the code, then finds UPT linked back and signs in
    /// as that account too.</summary>
    [PostgresFact]
    public async Task Reconnecting_while_the_first_request_holds_the_code_signs_in_both()
    {
        var hold = new HoldAfterCodeUse();
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var oid = "oid-" + Guid.NewGuid().ToString("N");
        var account = await app.SignInByEmail(AccountsApp.NewEmail());
        await app.Post("/me/identities/upt-microsoft", new { accessToken = TestAuth.Token(oid: oid) }, account.AccessToken);
        await app.Send(HttpMethod.Delete, "/me/identities/upt-microsoft", bearer: account.AccessToken);
        await app.Post("/auth/microsoft/reconnect/start", new { accessToken = TestAuth.Token(oid: oid) });
        var code = app.Email.CodeFor(account.User.Email!);
        hold.Arm();

        var first = app.Post("/auth/microsoft/reconnect/verify", new { accessToken = TestAuth.Token(oid: oid), code });
        await hold.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = app.Post("/auth/microsoft/reconnect/verify", new { accessToken = TestAuth.Token(oid: oid), code });
        await hold.SecondReader.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waited = await SomeoneWaitsOnALockAsync();
        hold.Release.SetResult();
        var answers = await Task.WhenAll(first, second);

        Assert.True(waited, "the second request should wait for the code the first one holds");
        Assert.All(await Task.WhenAll(answers.Select(AccountsApp.Tokens)), t => Assert.Equal((account.User.Id, true), (t.User.Id, t.User.UptLinked)));
    }

    /// <summary>A double tap where this account's own address was added between the request's reads: not
    /// <c>email-in-use</c> (the address is this account's), but 200.</summary>
    [PostgresFact]
    public async Task Adding_an_address_this_account_just_got_is_not_email_in_use()
    {
        var hold = new HoldOneRead(sql => Reads(sql, "users") && sql.Contains("verified_email =", StringComparison.Ordinal));
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var account = await app.SignInWithUpt("oid-" + Guid.NewGuid().ToString("N"), email: null);
        var email = AccountsApp.NewEmail();
        await app.Post("/me/email/start", new { email }, account.AccessToken);
        var code = app.Email.CodeFor(email);
        hold.Arm();

        var held = app.Post("/me/email/verify", new { email, code }, account.AccessToken);
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var winner = await app.Post("/me/email/verify", new { email, code }, account.AccessToken);
        hold.Release.SetResult();
        var late = await held;

        var lateBody = await late.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, winner.StatusCode);
        Assert.True(late.StatusCode == HttpStatusCode.OK, $"{(int)late.StatusCode} {lateBody}");
    }

    /// <summary>A double tap on changing the email (#75): the second request waits on the code the first one holds, then
    /// finds the change made: 200 for both, and one notice to the old address.</summary>
    [PostgresFact]
    public async Task Changing_the_email_while_the_first_request_holds_the_code_is_a_200_for_both()
    {
        var hold = new HoldAfterCodeUse();
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var upt = AccountsApp.NewUptEmail();
        var account = await app.SignInWithUpt("oid-" + Guid.NewGuid().ToString("N"), upt);
        var email = AccountsApp.NewEmail();
        await app.Post("/me/email/change/start", new { email }, account.AccessToken);
        var code = app.Email.CodeFor(email);
        hold.Arm();

        var first = app.Post("/me/email/change/verify", new { email, code }, account.AccessToken);
        await hold.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = app.Post("/me/email/change/verify", new { email, code }, account.AccessToken);
        await hold.SecondReader.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waited = await SomeoneWaitsOnALockAsync();
        hold.Release.SetResult();
        var answers = await Task.WhenAll(first, second);

        Assert.True(waited, "the second request should wait for the code the first one holds");
        foreach (var answer in answers)
        {
            var body = await answer.Content.ReadAsStringAsync();
            Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode} {body}");
            Assert.Equal(email, JsonDocument.Parse(body).RootElement.GetProperty("email").GetString());
        }

        Assert.Single(app.Email.Sent, m => m.To == upt);
    }

    /// <summary>The double tap on an account without UPT, whose change needs a code from each address: the first request
    /// holds both code rows until it has made the change; the second waits, then finds it made: 200 for both, one
    /// notice.</summary>
    [PostgresFact]
    public async Task Changing_the_email_with_two_codes_twice_at_once_is_a_200_for_both()
    {
        var hold = new HoldAfterCodeUse();
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var current = AccountsApp.NewEmail();
        var account = await app.SignInByEmail(current);
        var email = AccountsApp.NewEmail();
        var started = await app.Post("/me/email/change/start", new { email }, account.AccessToken);
        Assert.True(JsonDocument.Parse(await started.Content.ReadAsStringAsync()).RootElement.GetProperty("currentCodeRequired").GetBoolean());
        var (code, currentCode) = (app.Email.CodeFor(email), app.Email.CodeFor(current));
        hold.Arm();

        var first = app.Post("/me/email/change/verify", new { email, code, currentCode }, account.AccessToken);
        await hold.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = app.Post("/me/email/change/verify", new { email, code, currentCode }, account.AccessToken);
        await hold.SecondReader.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waited = await SomeoneWaitsOnALockAsync();
        hold.Release.SetResult();
        var answers = await Task.WhenAll(first, second);

        Assert.True(waited, "the second request should wait for the codes the first one holds");
        foreach (var answer in answers)
        {
            var body = await answer.Content.ReadAsStringAsync();
            Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode} {body}");
            Assert.Equal(email, JsonDocument.Parse(body).RootElement.GetProperty("email").GetString());
        }

        Assert.Single(app.Email.Sent, m => m.To == current && m.Subject == "Your CampusPulse email was changed");
    }

    /// <summary>Two changes to different addresses at once run one after the other on the account's row: the one held
    /// before locking it finds the other's address as the account's, replaces it, and tells that address, not the one
    /// it read before (#75).</summary>
    [PostgresFact]
    public async Task Two_changes_at_once_run_one_after_the_other()
    {
        var hold = new HoldOneRead(sql => Reads(sql, "users") && sql.Contains("FOR UPDATE", StringComparison.Ordinal));
        using var app = new AccountsApp(factory, services: s => s.ConfigureDbContext<CampusPulseDbContext>(o => o.AddInterceptors(hold)));
        var upt = AccountsApp.NewUptEmail();
        var account = await app.SignInWithUpt("oid-" + Guid.NewGuid().ToString("N"), upt);
        var (x, y) = (AccountsApp.NewEmail(), AccountsApp.NewEmail());
        await app.Post("/me/email/change/start", new { email = x }, account.AccessToken);
        await app.Post("/me/email/change/start", new { email = y }, account.AccessToken);
        hold.Arm();

        var held = app.Post("/me/email/change/verify", new { email = x, code = app.Email.CodeFor(x) }, account.AccessToken);
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var other = await app.Post("/me/email/change/verify", new { email = y, code = app.Email.CodeFor(y) }, account.AccessToken);
        hold.Release.SetResult();
        var late = await held;

        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        var lateBody = await late.Content.ReadAsStringAsync();
        Assert.True(late.StatusCode == HttpStatusCode.OK, $"{(int)late.StatusCode} {lateBody}");
        Assert.Equal(x, JsonDocument.Parse(lateBody).RootElement.GetProperty("email").GetString());
        Assert.Single(app.Email.Sent, m => m.To == upt); // y's change
        Assert.Single(app.Email.Sent, m => m.To == y && m.Subject == "Your CampusPulse email was changed"); // then x's
        await using var db = factory.CreateDbContext();
        Assert.Equal(new[] { upt, y }.Order(), (await db.PreviousEmails.Where(p => p.UserId == account.User.Id).Select(p => p.Email).ToListAsync()).Order());
    }
}
