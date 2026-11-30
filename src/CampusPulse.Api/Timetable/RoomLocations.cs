using System.Text.Json;
using CampusPulse.Api.Timetable.Import;

namespace CampusPulse.Api.Timetable;

/// <summary>How sure the curated data is (<c>data/rooms/README.md</c>): <see cref="Confirmed"/>, a source states it;
/// <see cref="Likely"/>, deduced from several. Apps may say "probably" for a likely one.</summary>
public enum LocationConfidence
{
    Confirmed,
    Likely,
}

/// <summary>A UPT building: its name (<see cref="ShortName"/> fits a list row, "Electro B"), postal address, and the point
/// to send directions to (the main entrance where OpenStreetMap has one, else the building's centre; WGS84).
/// © OpenStreetMap contributors, ODbL.</summary>
public sealed record BuildingResponse(string Code, string Name, string ShortName, string Address, double Latitude, double Longitude);

/// <summary>Where a room is: its building, and the floor when known (0 = ground floor). Each with how sure the data is;
/// <see cref="FloorConfidence"/> is null exactly when <see cref="Floor"/> is.</summary>
public sealed record RoomLocationResponse(BuildingResponse Building, LocationConfidence BuildingConfidence, int? Floor,
    LocationConfidence? FloorConfidence);

/// <summary>
/// Which building each room is in, and on which floor (CampusPulse-ro/api#66): the curated files in <c>data/rooms/</c>,
/// built into the assembly. A correction is a change to those files and a deploy; no import. Rooms the data doesn't place
/// (unknown, or not listed) have no location. The files are checked when first used, and a broken file fails loudly
/// (a test reads them on every build).
/// </summary>
public sealed class RoomLocations
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<RoomLocations> CuratedData = new(() => Parse(Resource("buildings.json"), Resource("room-buildings.json")));

    private readonly Dictionary<string, RoomLocationResponse> _byRoom;

    private RoomLocations(IReadOnlyList<BuildingResponse> buildings, Dictionary<string, RoomLocationResponse> byRoom)
    {
        Buildings = buildings;
        _byRoom = byRoom;
    }

    /// <summary>The data in <c>data/rooms/</c>.</summary>
    public static RoomLocations Curated => CuratedData.Value;

    public IReadOnlyList<BuildingResponse> Buildings { get; }

    /// <summary>The rooms the data places, by code.</summary>
    public IReadOnlyCollection<string> PlacedRooms => _byRoom.Keys;

    /// <summary>Where the room is, or null when the data doesn't place it (or there is no room).</summary>
    public RoomLocationResponse? Of(string? roomCode) => roomCode is null ? null : _byRoom.GetValueOrDefault(roomCode);

    /// <summary>Reads and checks the two files: unique codes, coordinates in range, every room's building listed, a known
    /// confidence, a floor exactly with its confidence, and room codes as the import writes them.</summary>
    public static RoomLocations Parse(string buildingsJson, string roomsJson)
    {
        var buildingRows = JsonSerializer.Deserialize<List<BuildingRow>>(buildingsJson, Json)
            ?? throw new InvalidDataException("buildings.json: not a list.");
        var buildings = new Dictionary<string, BuildingResponse>(StringComparer.Ordinal);
        foreach (var b in buildingRows)
        {
            if (string.IsNullOrWhiteSpace(b.Code) || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.ShortName)
                || string.IsNullOrWhiteSpace(b.Address) || b.Latitude is not { } latitude || b.Longitude is not { } longitude
                || latitude is not (>= -90 and <= 90) || longitude is not (>= -180 and <= 180) || (latitude == 0 && longitude == 0))
            {
                throw new InvalidDataException($"buildings.json: \"{b.Code}\" needs a code, name, short name, address and coordinates.");
            }

            if (!buildings.TryAdd(b.Code, new BuildingResponse(b.Code, b.Name, b.ShortName, b.Address, latitude, longitude)))
            {
                throw new InvalidDataException($"buildings.json: \"{b.Code}\" is listed twice.");
            }
        }

        var roomRows = JsonSerializer.Deserialize<List<RoomRow>>(roomsJson, Json) ?? throw new InvalidDataException("room-buildings.json: not a list.");
        var byRoom = new Dictionary<string, RoomLocationResponse>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in roomRows)
        {
            var where = $"room-buildings.json: \"{r.Room}\"";
            if (string.IsNullOrWhiteSpace(r.Room) || CellText.NormalizeRoom(r.Room) != r.Room)
            {
                throw new InvalidDataException($"{where} isn't a room code as the import writes it ({CellText.NormalizeRoom(r.Room ?? "")}).");
            }

            if (!seen.Add(r.Room))
            {
                throw new InvalidDataException($"{where} is listed twice.");
            }

            if ((r.FloorConfidence is null) != (r.Floor is null))
            {
                throw new InvalidDataException($"{where}: floor and floorConfidence go together.");
            }

            switch (r.Confidence)
            {
                case "unknown" when r.Building is null && r.Floor is null:
                    continue;
                case "confirmed" or "likely" when r.Building is not null:
                    break;
                default:
                    throw new InvalidDataException(
                        $"{where}: confidence \"{r.Confidence}\" needs a building (confirmed, likely) or none and no floor (unknown).");
            }

            if (!buildings.TryGetValue(r.Building!, out var building))
            {
                throw new InvalidDataException($"{where}: building \"{r.Building}\" isn't in buildings.json.");
            }

            byRoom[r.Room] = new RoomLocationResponse(building, Confidence(r.Confidence, where), r.Floor,
                r.FloorConfidence is null ? null : Confidence(r.FloorConfidence, where));
        }

        return new RoomLocations([.. buildings.Values], byRoom);
    }

    private static LocationConfidence Confidence(string text, string where) => text switch
    {
        "confirmed" => LocationConfidence.Confirmed,
        "likely" => LocationConfidence.Likely,
        _ => throw new InvalidDataException($"{where}: confidence \"{text}\" isn't confirmed or likely."),
    };

    private static string Resource(string name)
    {
        using var stream = typeof(RoomLocations).Assembly.GetManifestResourceStream($"CampusPulse.Api.Rooms.{name}")
            ?? throw new InvalidDataException($"data/rooms/{name} isn't built into the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // The files' other fields (sources, evidence, OSM ids, notes) are for people; the API reads these.
    private sealed record BuildingRow(string Code, string Name, string ShortName, string Address, double? Latitude, double? Longitude);

    private sealed record RoomRow(string Room, string? Building, int? Floor, string Confidence, string? FloorConfidence);
}
