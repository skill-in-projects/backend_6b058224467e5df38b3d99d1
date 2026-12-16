using System.Net;
using System.Text.Json;
using Backend.Domain;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// The pharmacies near the clinic, saved in the database. Pressing "Update the list" asks Google Places once and replaces the
/// saved list in one transaction: pharmacies Google still shows are added or refreshed, and those it no longer shows (or that
/// have permanently closed) are removed. When Google is paused or fails, the saved list is kept and shown.
/// The clinic's position is looked up once from its address and kept in the database; it is looked up again only when the address changes.
/// </summary>
public sealed class NearbyPharmacies
{
    private const string SearchPath = "/v1/places:searchText";
    private const string GeocodePath = "/maps/api/geocode/json";
    private const string FieldMask = "places.id,places.displayName,places.formattedAddress,places.location,places.businessStatus";
    private const string PausedMessage = "Pharmacy search is paused for now. The list shown is the last one saved.";
    private const string UnavailableMessage = "Pharmacy search is unavailable right now. The list shown is the last one saved. Try again later.";
    private const string NoneFoundMessage = "No pharmacies were found near the clinic. The list shown is the last one saved.";
    private const string AddressNotFoundMessage = "The clinic's address could not be found on the map right now. The list shown is the last one saved.";
    private const int SearchRadiusMeters = 2000;
    private const int MaxResults = 20;

    private readonly Database _db;
    private readonly ClinicOptions _clinic;
    private readonly TimeProvider _time;

    public NearbyPharmacies(Database db, ClinicOptions clinic, TimeProvider time)
    {
        _db = db;
        _clinic = clinic;
        _time = time;
    }

    /// <summary>One row per pharmacy, keyed by Google's place id, so a pharmacy can appear only once. The clinic's position has one row.</summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS nearby_pharmacies (
                place_id    text PRIMARY KEY,
                name        text NOT NULL,
                address     text NOT NULL,
                latitude    double precision NOT NULL,
                longitude   double precision NOT NULL,
                fetched_at  timestamptz NOT NULL
            );
            CREATE TABLE IF NOT EXISTS clinic_location (
                id          integer PRIMARY KEY CHECK (id = 1),
                address     text NOT NULL,
                latitude    double precision NOT NULL,
                longitude   double precision NOT NULL
            );
            """, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The saved list, nearest first. Reads the database only. Distances stay empty until the first update.</summary>
    public Task<NearbyPharmaciesResult> ListAsync(CancellationToken ct) => ReadAsync(null, ct);

    /// <summary>Asks Google once and saves the result. If Google cannot answer, or finds nothing, the saved list is left as it is.</summary>
    public async Task<NearbyPharmaciesResult> RefreshAsync(CancellationToken ct)
    {
        if (!GoogleGateway.IsConfigured) return await ReadAsync(UnavailableMessage, ct);

        List<GooglePlace> places;
        try
        {
            var clinic = await ClinicLocationAsync(ct);
            places = await SearchGoogleAsync(clinic, ct);
        }
        catch (SearchFailedException ex)
        {
            return await ReadAsync(ex.Message, ct);
        }

        if (places.Count == 0) return await ReadAsync(NoneFoundMessage, ct);

        await SaveAsync(places.DistinctBy(p => p.Id).ToList(), ct);
        return await ReadAsync(null, ct);
    }

    private async Task<NearbyPharmaciesResult> ReadAsync(string? message, CancellationToken ct)
    {
        var clinic = await SavedClinicLocationAsync(ct);

        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT name, address, latitude, longitude, fetched_at FROM nearby_pharmacies", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var pharmacies = new List<NearbyPharmacy>();
        DateTimeOffset? updatedAt = null;
        while (await reader.ReadAsync(ct))
        {
            var fetchedAt = reader.GetFieldValue<DateTimeOffset>(4);
            if (updatedAt is null || fetchedAt > updatedAt) updatedAt = fetchedAt;
            int? distance = clinic is null ? null : DistanceMeters(clinic.Latitude, clinic.Longitude, reader.GetDouble(2), reader.GetDouble(3));
            pharmacies.Add(new NearbyPharmacy(reader.GetString(0), reader.GetString(1), distance));
        }

        return new NearbyPharmaciesResult(updatedAt, pharmacies.OrderBy(p => p.DistanceMeters ?? int.MaxValue).ThenBy(p => p.Name).ToList(), message);
    }

    private async Task SaveAsync(IReadOnlyList<GooglePlace> places, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        await using var conn = await _db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        foreach (var place in places)
        {
            await using var upsert = new NpgsqlCommand("""
                INSERT INTO nearby_pharmacies (place_id, name, address, latitude, longitude, fetched_at)
                VALUES (@id, @name, @address, @latitude, @longitude, @now)
                ON CONFLICT (place_id) DO UPDATE SET
                    name = EXCLUDED.name,
                    address = EXCLUDED.address,
                    latitude = EXCLUDED.latitude,
                    longitude = EXCLUDED.longitude,
                    fetched_at = EXCLUDED.fetched_at
                """, conn, tx);
            upsert.Parameters.AddWithValue("id", place.Id);
            upsert.Parameters.AddWithValue("name", place.Name);
            upsert.Parameters.AddWithValue("address", place.Address);
            upsert.Parameters.AddWithValue("latitude", place.Latitude);
            upsert.Parameters.AddWithValue("longitude", place.Longitude);
            upsert.Parameters.AddWithValue("now", now);
            await upsert.ExecuteNonQueryAsync(ct);
        }

        // Rows this refresh did not see again: Google no longer lists them, or they have permanently closed.
        await using var cleanup = new NpgsqlCommand("DELETE FROM nearby_pharmacies WHERE fetched_at < @now", conn, tx);
        cleanup.Parameters.AddWithValue("now", now);
        await cleanup.ExecuteNonQueryAsync(ct);

        await tx.CommitAsync(ct);
    }

    /// <summary>The clinic's position from the database when the address has not changed; otherwise it is looked up once and saved.</summary>
    private async Task<ClinicLocation> ClinicLocationAsync(CancellationToken ct)
    {
        var saved = await SavedClinicLocationAsync(ct);
        if (saved is not null && saved.Address == _clinic.Address) return saved;

        var found = await GeocodeAsync(_clinic.Address, ct);

        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO clinic_location (id, address, latitude, longitude) VALUES (1, @address, @latitude, @longitude)
            ON CONFLICT (id) DO UPDATE SET address = EXCLUDED.address, latitude = EXCLUDED.latitude, longitude = EXCLUDED.longitude
            """, conn);
        cmd.Parameters.AddWithValue("address", found.Address);
        cmd.Parameters.AddWithValue("latitude", found.Latitude);
        cmd.Parameters.AddWithValue("longitude", found.Longitude);
        await cmd.ExecuteNonQueryAsync(ct);

        return found;
    }

    private async Task<ClinicLocation?> SavedClinicLocationAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT address, latitude, longitude FROM clinic_location WHERE id = 1", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ClinicLocation(reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2));
    }

    private static async Task<ClinicLocation> GeocodeAsync(string address, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await GoogleGateway.GetAsync("maps", $"{GeocodePath}?address={Uri.EscapeDataString(address)}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SearchFailedException(AddressNotFoundMessage);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw new SearchFailedException(MessageFor(response.StatusCode, text, AddressNotFoundMessage));
            try
            {
                using var doc = JsonDocument.Parse(text);
                var location = doc.RootElement.GetProperty("results")[0].GetProperty("geometry").GetProperty("location");
                return new ClinicLocation(address, location.GetProperty("lat").GetDouble(), location.GetProperty("lng").GetDouble());
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException)
            {
                throw new SearchFailedException(AddressNotFoundMessage);
            }
        }
    }

    private static async Task<List<GooglePlace>> SearchGoogleAsync(ClinicLocation clinic, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            textQuery = "pharmacy",
            languageCode = "en",
            maxResultCount = MaxResults,
            locationBias = new
            {
                circle = new { center = new { latitude = clinic.Latitude, longitude = clinic.Longitude }, radius = SearchRadiusMeters },
            },
        });

        HttpResponseMessage response;
        try
        {
            response = await GoogleGateway.PostJsonAsync("places", SearchPath, body, FieldMask);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SearchFailedException(UnavailableMessage);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw new SearchFailedException(MessageFor(response.StatusCode, text, UnavailableMessage));
            try
            {
                return ReadPlaces(text);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                throw new SearchFailedException(UnavailableMessage);
            }
        }
    }

    private static List<GooglePlace> ReadPlaces(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("places", out var places)) return [];
        return places.EnumerateArray().Select(ReadPlace).OfType<GooglePlace>().ToList();
    }

    /// <summary>Skips a place with no name, no address, no usable position, or one that has permanently closed.</summary>
    private static GooglePlace? ReadPlace(JsonElement place)
    {
        if (place.TryGetProperty("businessStatus", out var status) && status.GetString() == "CLOSED_PERMANENTLY") return null;

        var id = Text(place, "id");
        var name = place.TryGetProperty("displayName", out var display) ? Text(display, "text") : null;
        var address = Text(place, "formattedAddress");
        if (id is null || name is null || address is null) return null;
        if (!place.TryGetProperty("location", out var location)) return null;
        if (!location.TryGetProperty("latitude", out var lat) || !lat.TryGetDouble(out var latitude)) return null;
        if (!location.TryGetProperty("longitude", out var lng) || !lng.TryGetDouble(out var longitude)) return null;
        if (latitude is < -90 or > 90 || longitude is < -180 or > 180 || (latitude == 0 && longitude == 0)) return null;

        return new GooglePlace(id, name, address, latitude, longitude);
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text
            ? text
            : null;

    /// <summary>The platform's own refusal (out of credits, a daily limit) has a top-level "code" field; without it the 402 / 429 came from Google.</summary>
    private static string MessageFor(HttpStatusCode status, string text, string fallback)
    {
        if (status is not (HttpStatusCode.PaymentRequired or HttpStatusCode.TooManyRequests)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var platformRefusal = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String;
            return platformRefusal ? PausedMessage : fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    /// <summary>Metres between two points on the Earth's surface (haversine formula).</summary>
    private static int DistanceMeters(double lat1, double lng1, double lat2, double lng2)
    {
        const double earthRadiusMeters = 6371000;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLng = (lng2 - lng1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return (int)Math.Round(2 * earthRadiusMeters * Math.Asin(Math.Sqrt(a)));
    }

    private sealed record GooglePlace(string Id, string Name, string Address, double Latitude, double Longitude);

    private sealed record ClinicLocation(string Address, double Latitude, double Longitude);

    private sealed class SearchFailedException(string message) : Exception(message);
}

/// <summary>A saved pharmacy. DistanceMeters is null until the clinic's position is known.</summary>
public sealed record NearbyPharmacy(string Name, string Address, int? DistanceMeters);

/// <summary>The saved list (nearest first), when it was last refreshed, and a note when the last refresh did not work.</summary>
public sealed record NearbyPharmaciesResult(DateTimeOffset? UpdatedAt, IReadOnlyList<NearbyPharmacy> Pharmacies, string? Message);
