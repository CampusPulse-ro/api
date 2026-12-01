using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace CampusPulse.Api.Tests;

/// <summary>
/// The error bodies in the contract (#79): <see cref="ProblemTypes"/> is every <c>type</c> the code sends, and the
/// document describes them, each response's extension fields, Retry-After, and the 400/413 any malformed request gets.
/// </summary>
public sealed partial class ProblemTypesTests(CampusPulseAppFactory factory) : IClassFixture<CampusPulseAppFactory>
{
    private const string Rfc9110 = "https://tools.ietf.org/html/rfc9110#section-";

    /// <summary>The ASP.NET link for a problem of <paramref name="status"/> written without a type.</summary>
    private static readonly Dictionary<int, string> RfcLinks = new()
    {
        [400] = Rfc9110 + "15.5.1",
        [404] = Rfc9110 + "15.5.5",
        [500] = Rfc9110 + "15.6.1",
        [502] = Rfc9110 + "15.6.3",
        [504] = Rfc9110 + "15.6.5",
    };

    /// <summary>
    /// Reads the source for every problem the code writes: <c>Problems.Of(status, "type", …)</c> (a ternary between two
    /// types too), the ProblemDetails initializers with <c>Type = "…"</c>, and the problems written without a type
    /// (<c>TypedResults.Problem(statusCode: …)</c>, an initializer with only a <c>Status</c>), which get the status's RFC
    /// 9110 link. Plus the 500 of the exception handler. Compared both ways, so a new type and a type no longer sent both
    /// fail here.
    /// </summary>
    [Fact]
    public void Every_type_the_code_sends_is_in_the_contract_and_no_other()
    {
        var sent = new HashSet<(string Type, int Status)> { (RfcLinks[500], 500) };
        var calls = 0;
        foreach (var file in SourceFiles())
        {
            var source = File.ReadAllText(file);
            calls += ProblemsOfCall().Count(source);
            foreach (Match m in ProblemsOf().Matches(source))
            {
                calls--;
                foreach (var type in m.Groups.Values.Skip(2).Where(g => g.Success).Select(g => g.Value))
                {
                    sent.Add((type, int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
                }
            }

            foreach (Match m in TypedInitializer().Matches(source))
            {
                sent.Add((m.Groups[1].Value, int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)));
            }

            foreach (Match m in UntypedResult().Matches(source))
            {
                if (!source[m.Index..source.IndexOf(");", m.Index, StringComparison.Ordinal)].Contains("type:", StringComparison.Ordinal))
                {
                    var status = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    sent.Add((RfcLinks[status], status));
                }
            }

            foreach (Match m in InitializerStatus().Matches(source))
            {
                if (!source[Math.Max(0, m.Index - 200)..m.Index].Contains("Type = \"", StringComparison.Ordinal))
                {
                    var status = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    sent.Add((RfcLinks[status], status));
                }
            }
        }

        Assert.Equal(0, calls); // every Problems.Of was read: a call the pattern misses would hide its type
        var listed = ProblemTypes.All.SelectMany(t => t.Statuses.Select(s => (t.Type, Status: s))).ToHashSet();
        Assert.Empty(sent.Except(listed).Select(t => $"{t.Status} {t.Type}: sent, not in ProblemTypes"));
        Assert.Empty(listed.Except(sent).Select(t => $"{t.Status} {t.Type}: in ProblemTypes, not sent"));
        Assert.Equal(ProblemTypes.All.Count, ProblemTypes.All.Select(t => t.Type).Distinct().Count());
    }

    /// <summary>The RFC links listed are what ASP.NET writes for a problem without a type, and every problem carries
    /// requestId and traceId, as the contract's ProblemDetails requires.</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(504)]
    public async Task A_problem_without_a_type_gets_the_listed_RFC_link(int status)
    {
        using var scope = factory.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, TraceIdentifier = "req-1" };
        http.Response.Body = new MemoryStream();
        http.Response.StatusCode = status;

        await scope.ServiceProvider.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = new ProblemDetails { Status = status, Title = "Something" },
        });

        http.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Response.Body);
        Assert.Equal(RfcLinks[status], body.GetProperty("type").GetString());
        Assert.Contains(ProblemTypes.All, t => t.Type == RfcLinks[status] && t.Statuses.Contains(status));
        Assert.Equal("req-1", body.GetProperty("requestId").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task The_contract_lists_every_type_and_what_every_problem_has()
    {
        var schemas = (await Document()).GetProperty("components").GetProperty("schemas");

        var types = schemas.GetProperty("ProblemType").GetProperty("enum").EnumerateArray().Select(t => t.GetString()).ToList();
        var problem = schemas.GetProperty("ProblemDetails");
        var required = problem.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Order(StringComparer.Ordinal);

        Assert.Equal(ProblemTypes.All.Select(t => t.Type), types);
        Assert.Equal("#/components/schemas/ProblemType", problem.GetProperty("properties").GetProperty("type").GetProperty("$ref").GetString());
        Assert.Equal(["requestId", "status", "title", "traceId", "type"], required);
    }

    /// <summary>Each response whose problems carry extension fields references the schema that has them.</summary>
    [Theory]
    [InlineData("/auth/microsoft", "409", "EmailHintProblem")]
    [InlineData("/me", "409", "EmailHintProblem")]
    [InlineData("/auth/email/verify", "409", "AccountUsesAnotherEmailProblem")]
    [InlineData("/me/email/change/verify", "400", "WrongCodesProblem")]
    public async Task Responses_with_extension_fields_reference_their_schema(string path, string status, string schema)
    {
        var doc = await Document();

        var reference = doc.GetProperty("paths").GetProperty(path).GetProperty("post").GetProperty("responses").GetProperty(status)
            .GetProperty("content").GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString();
        var fields = doc.GetProperty("components").GetProperty("schemas").GetProperty(schema).GetProperty("allOf")[1]
            .GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();

        string[] expected = schema switch
        {
            "EmailHintProblem" => ["emailHint"],
            "AccountUsesAnotherEmailProblem" => ["emailHint", "uptLinked"],
            _ => ["wrongCodes"],
        };
        Assert.Equal($"#/components/schemas/{schema}", reference);
        Assert.Equal(expected, fields);
    }

    /// <summary>Every error response is a documented problem; every 429 says Retry-After; any operation with a body can
    /// get the 400 invalid-request and the 413 body-too-large, and one with query parameters the 400.</summary>
    [Fact]
    public async Task Every_error_response_is_documented()
    {
        var doc = await Document();
        string[] known = ["ProblemDetails", "EmailHintProblem", "AccountUsesAnotherEmailProblem", "WrongCodesProblem"];

        foreach (var path in doc.GetProperty("paths").EnumerateObject())
        {
            foreach (var op in path.Value.EnumerateObject())
            {
                var name = $"{op.Name} {path.Name}";
                var responses = op.Value.GetProperty("responses");
                foreach (var response in responses.EnumerateObject().Where(r => r.Value.TryGetProperty("content", out var c)
                             && c.TryGetProperty("application/problem+json", out _)))
                {
                    var schema = response.Value.GetProperty("content").GetProperty("application/problem+json").GetProperty("schema")
                        .GetProperty("$ref").GetString()!;
                    Assert.True(known.Any(k => schema == $"#/components/schemas/{k}"), $"{name} {response.Name}: {schema}");
                }

                if (responses.TryGetProperty("429", out var tooMany))
                {
                    Assert.True(tooMany.TryGetProperty("headers", out var headers) && headers.TryGetProperty("Retry-After", out _),
                        $"{name}: 429 without Retry-After");
                }

                var hasBody = op.Value.TryGetProperty("requestBody", out _);
                var hasQuery = op.Value.TryGetProperty("parameters", out var parameters)
                    && parameters.EnumerateArray().Any(p => p.GetProperty("in").GetString() == "query");
                if (hasBody || hasQuery)
                {
                    Assert.True(responses.TryGetProperty("400", out _), $"{name}: no 400");
                }

                if (hasBody)
                {
                    Assert.True(responses.TryGetProperty("413", out _), $"{name}: no 413");
                }

                var statuses = responses.EnumerateObject().Select(r => r.Name).ToList();
                Assert.Equal(statuses.Order(StringComparer.Ordinal), statuses);
            }
        }
    }

    private async Task<JsonElement> Document() => await factory.CreateClient().GetFromJsonAsync<JsonElement>("/openapi/v1.json");

    private static IEnumerable<string> SourceFiles()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "CampusPulse.Api")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Directory.EnumerateFiles(Path.Combine(dir.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"Problems\.Of\(")]
    private static partial Regex ProblemsOfCall();

    [GeneratedRegex(@"Problems\.Of\(\s*StatusCodes\.Status(\d{3})\w*,\s*(?:""([a-z0-9-]+)""|\w+\s*\?\s*""([a-z0-9-]+)""\s*:\s*""([a-z0-9-]+)"")")]
    private static partial Regex ProblemsOf();

    [GeneratedRegex(@"Type = ""([a-z0-9-]+)"",\s*Status = StatusCodes\.Status(\d{3})")]
    private static partial Regex TypedInitializer();

    [GeneratedRegex(@"TypedResults\.Problem\(statusCode: StatusCodes\.Status(\d{3})")]
    private static partial Regex UntypedResult();

    [GeneratedRegex(@"Status = StatusCodes\.Status(\d{3})")]
    private static partial Regex InitializerStatus();
}
