using System.Security.Cryptography;
using CampusPulse.Api.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace CampusPulse.Api.Tests;

/// <summary>Microsoft changed its signing keys since the API loaded them (api#270): a UPT token in a body is checked with the new ones.</summary>
public sealed class EntraKeyChangeTests
{
    private static readonly RsaSecurityKey OldKey = new(RSA.Create(2048)) { KeyId = "old-key" };

    private sealed class Keys : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public int Asked { get; private set; }

        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
        {
            var configuration = new OpenIdConnectConfiguration { Issuer = TestAuth.Issuer() };
            configuration.SigningKeys.Add(Asked == 0 ? OldKey : TestAuth.Key);
            return Task.FromResult(configuration);
        }

        public void RequestRefresh() => Asked++;
    }

    [Fact]
    public async Task A_token_signed_with_a_new_key_has_the_keys_loaded_again()
    {
        var keys = new Keys();
        using var plain = new WebApplicationFactory<Program>();
        using var app = plain.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=2");
            TestAuth.Configure(builder);
            builder.ConfigureTestServices(services => services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                options.ConfigurationManager = keys));
        });
        var entra = app.Services.GetRequiredService<EntraTokenValidator>();
        async Task<EntraCheck> Check(string token) => (await entra.ValidateAsync(token, CancellationToken.None)).Result;

        // The key known is enough; a token that is wrong in another way asks for nothing.
        Assert.Equal(EntraCheck.Valid, await Check(TestAuth.Token(signWith: OldKey)));
        Assert.Equal(EntraCheck.Invalid, await Check(TestAuth.Token(signWith: OldKey, expired: true)));
        Assert.Equal(0, keys.Asked);

        Assert.Equal(EntraCheck.Valid, await Check(TestAuth.Token()));
        Assert.Equal(1, keys.Asked);

        // A key nobody has: asked once, then refused.
        Assert.Equal(EntraCheck.Invalid, await Check(TestAuth.Token(signWith: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "nobodys" })));
        Assert.Equal(2, keys.Asked);
    }
}
