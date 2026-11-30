using System.Data.Common;
using System.Net;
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
}
