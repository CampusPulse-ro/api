using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CampusPulse.Api.Timetable;
using CampusPulse.Api.Timetable.Import;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Api.Tests;

/// <summary>The curated room locations (<c>data/rooms/</c>, #66): they read, and they check what they say.</summary>
public sealed class RoomLocationDataTests
{
    [Fact]
    public void The_curated_data_reads_and_places_the_timetables_rooms()
    {
        var data = RoomLocations.Curated;

        Assert.Equal(13, data.Buildings.Count);
        var b528a = data.Of("B528A")!;
        Assert.Equal(("ELECTRO-B", "Electro B", (int?)5, LocationConfidence.Confirmed, (LocationConfidence?)LocationConfidence.Confirmed),
            (b528a.Building.Code, b528a.Building.ShortName, b528a.Floor, b528a.BuildingConfidence, b528a.FloorConfidence));
        Assert.Equal("Bulevardul Vasile Pârvan 2, 300223 Timișoara", data.Of("A101")!.Building.Address);
        Assert.Equal(("OROLOGERIE", (int?)4, LocationConfidence.Likely), (data.Of("OROLOGERIE-407")!.Building.Code, data.Of("OROLOGERIE-407")!.Floor,
            data.Of("OROLOGERIE-407")!.FloorConfidence!.Value));
        Assert.Equal(("ASPC", (int?)3), (data.Of("ASPC-A303")!.Building.Code, data.Of("ASPC-A303")!.Floor));
        Assert.Equal(("MPT", "MPT"), (data.Of("MPT-A1")!.Building.Code, data.Of("MPT-M102")!.Building.Code));
        Assert.Equal(("SPM", (int?)0), (data.Of("SPM-CIDUCOS")!.Building.Code, data.Of("SPM-CIDUCOS")!.Floor));
        Assert.Equal(LocationConfidence.Likely, data.Of("MP")!.BuildingConfidence);
        Assert.Null(data.Of("D1")!.Floor);
        Assert.Null(data.Of("D1")!.FloorConfidence);
        Assert.Null(data.Of("NOKIA"));     // unknown: listed, not guessed
        Assert.Null(data.Of("FAKELMANN")); // its building isn't in the data yet
        Assert.Null(data.Of("K210"));      // not listed
        Assert.Null(data.Of(null));
        Assert.All(data.PlacedRooms, code => Assert.Equal(CellText.NormalizeRoom(code), code));
        Assert.All(data.Buildings, b => Assert.True(b.Latitude is > 45.74 and < 45.75 && b.Longitude is > 21.22 and < 21.24, b.Code));
    }

    private const string Building = """[{ "code": "X", "name": "X building", "shortName": "X", "address": "Somewhere 1", "latitude": 45.7, "longitude": 21.2 }]""";

    [Theory]
    [InlineData("""[{ "room": "A1", "building": "Y", "floor": null, "confidence": "confirmed", "floorConfidence": null }]""", "isn't in buildings.json")]
    [InlineData("""[{ "room": "A1", "building": "X", "floor": 1, "confidence": "confirmed", "floorConfidence": null }]""", "go together")]
    [InlineData("""[{ "room": "A1", "building": "X", "floor": null, "confidence": "maybe", "floorConfidence": null }]""", "confidence \"maybe\"")]
    [InlineData("""[{ "room": "A1", "building": "X", "floor": null, "confidence": "unknown", "floorConfidence": null }]""", "confidence \"unknown\"")]
    [InlineData("""[{ "room": "A1", "building": "X", "floor": 2, "confidence": "likely", "floorConfidence": "sure" }]""", "isn't confirmed or likely")]
    [InlineData("""[{ "room": "a1", "building": "X", "floor": null, "confidence": "confirmed", "floorConfidence": null }]""", "as the import writes it")]
    [InlineData("""[{ "room": "A1", "building": "X", "floor": null, "confidence": "confirmed", "floorConfidence": null }, { "room": "A1", "building": null, "floor": null, "confidence": "unknown", "floorConfidence": null }]""", "listed twice")]
    public void A_mistake_in_the_files_is_refused_with_where_it_is(string rooms, string problem) =>
        Assert.Contains(problem, Assert.Throws<InvalidDataException>(() => RoomLocations.Parse(Building, rooms)).Message);

    [Theory]
    [InlineData("45.7", "145.7")]
    [InlineData(", \"latitude\": 45.7, \"longitude\": 21.2", "")]
    [InlineData("45.7", "0")]
    public void A_building_without_coordinates_is_refused(string replace, string with) =>
        Assert.Contains("\"X\" needs", Assert.Throws<InvalidDataException>(() => RoomLocations.Parse(
            Building.Replace(replace, with).Replace("21.2", with == "0" ? "0" : "21.2"), "[]")).Message);
}

/// <summary>The (invented) test workbook imported, with two of its rooms renamed to real codes: <c>K210</c> to
/// <c>B528A</c> (placed: Electro B, floor 5) and <c>Q202</c> to <c>NOKIA</c> (unknown).</summary>
public sealed class ImportedTimetableWithRealRooms : IAsyncLifetime
{
    public PostgresAppFactory Factory { get; } = new();

    public async Task InitializeAsync()
    {
        await Factory.InitializeAsync();
        if (Factory.ConnectionString is null)
        {
            return; // no Postgres here: the tests are skipped
        }

        var overrides = ImportOverrides.Parse(TimetableParserTests.Overrides);
        using var workbook = TimetableParserTests.Workbook();
        var bytes = workbook.Bytes();
        using var stream = new MemoryStream(bytes);
        var file = new ImportFile("orar", "orar.xlsx", ImportTimetableCommand.Sha256(bytes),
            new SheetParser(overrides).Parse("orar", "orar.xlsx", SheetGrid.Load(stream)));
        await using var db = Factory.CreateDbContext();
        var exit = await new TimetableImporter(db, TimeProvider.System, TextWriter.Null)
            .RunAsync(overrides, new string('0', 64), [file], dryRun: false, force: false, CancellationToken.None);
        if (exit != ImportExit.Done)
        {
            throw new InvalidOperationException($"the test import exited {exit}");
        }

        await db.Rooms.Where(r => r.Code == "K210").ExecuteUpdateAsync(set => set.SetProperty(r => r.Code, "B528A"));
        await db.Rooms.Where(r => r.Code == "Q202").ExecuteUpdateAsync(set => set.SetProperty(r => r.Code, "NOKIA"));
    }

    public Task DisposeAsync() => ((IAsyncLifetime)Factory).DisposeAsync();
}

/// <summary>Rooms and classes carry where the room is (#66).</summary>
public sealed class RoomLocationApiTests(ImportedTimetableWithRealRooms timetable) : IClassFixture<ImportedTimetableWithRealRooms>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static async Task<T> Get<T>(HttpClient client, string path, string oid)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestAuth.Token(oid: oid));
        var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"GET {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    [PostgresFact]
    public async Task Rooms_and_their_classes_carry_the_building_and_floor()
    {
        var client = timetable.Factory.CreateClient();
        var oid = "oid-" + Guid.NewGuid().ToString("N");
        var me = new HttpRequestMessage(HttpMethod.Post, "/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestAuth.Token(oid: oid));
        (await client.SendAsync(me)).EnsureSuccessStatusCode();

        var rooms = await Get<List<RoomResponse>>(client, "/rooms", oid);
        var b528a = rooms.Single(r => r.Code == "B528A").Location!;
        Assert.Equal(("ELECTRO-B", "Clădirea Electro, corpul B", "Electro B", (int?)5, LocationConfidence.Confirmed),
            (b528a.Building.Code, b528a.Building.Name, b528a.Building.ShortName, b528a.Floor, b528a.BuildingConfidence));
        Assert.Null(rooms.Single(r => r.Code == "NOKIA").Location);
        Assert.Null(rooms.Single(r => r.Code == "AULA").Location);

        var day = await Get<RoomTimetableResponse>(client, "/rooms/b528a/timetable?date=2030-09-30", oid);
        Assert.Equal(("B528A", "ELECTRO-B"), (day.Room.Code, day.Room.Location!.Building.Code));
        Assert.Single(day.Occurrences);

        var programmes = await Get<List<ProgrammeResponse>>(client, "/timetable/programmes", oid);
        var group = programmes.Single(p => p.Code == "ALFA").Years.Single(y => y.Year == 1).Groups.Single(g => g.Series == "X" && g.Label == "1.1");
        var week = await Get<TimetableResponse>(client, $"/timetable/groups/{group.Id}?from=2030-09-30", oid);
        var geometry = week.Occurrences.First(o => o.Room == "B528A");
        Assert.Equal(("Electro B", (int?)5, 45.747317, 21.226218), (geometry.RoomLocation!.Building.ShortName, geometry.RoomLocation.Floor,
            geometry.RoomLocation.Building.Latitude, geometry.RoomLocation.Building.Longitude));
        Assert.All(week.Occurrences.Where(o => o.Room != "B528A"), o => Assert.Null(o.RoomLocation));
    }

    /// <summary>The wire shape the apps read: camelCase, the confidences as words.</summary>
    [PostgresFact]
    public async Task The_location_is_written_as_the_contract_describes_it()
    {
        var client = timetable.Factory.CreateClient();
        var oid = "oid-" + Guid.NewGuid().ToString("N");
        var me = new HttpRequestMessage(HttpMethod.Post, "/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestAuth.Token(oid: oid));
        (await client.SendAsync(me)).EnsureSuccessStatusCode();

        var day = await Get<JsonElement>(client, "/rooms/B528A/timetable?date=2030-09-30", oid);
        var location = day.GetProperty("room").GetProperty("location");

        Assert.Equal("confirmed", location.GetProperty("buildingConfidence").GetString());
        Assert.Equal("confirmed", location.GetProperty("floorConfidence").GetString());
        Assert.Equal(5, location.GetProperty("floor").GetInt32());
        Assert.Equal("Electro B", location.GetProperty("building").GetProperty("shortName").GetString());
        Assert.Equal(45.747317, location.GetProperty("building").GetProperty("latitude").GetDouble());
    }
}
