using System.Globalization;

namespace Backend.Domain;

/// <summary>One row of the old system's visit list after the check. Nothing is saved from it yet.</summary>
public sealed record ImportRowResult(int Row, string Patient, string Date, string Time, string Service, string Result, string Reason);

/// <summary>The request body of the import check: the pasted file as text.</summary>
public sealed record ImportCheckRequest(string? Csv);

/// <summary>Checks each row of an old-system visit list: the fields must be present and in the right form.
/// A refused row gets a reason; the rest of the file is still checked.</summary>
public static class VisitImportCheck
{
    private static readonly string[] Columns = ["patient", "phone", "date", "time", "service"];

    /// <summary>Rows are split on commas, so a comma inside a name is not supported yet. Times are read on the clinic's clock.</summary>
    public static IReadOnlyList<ImportRowResult> Check(string csv, IReadOnlySet<string> serviceNames, TimeZoneInfo zone)
    {
        // Keep the file's own row numbers (the first line is row 1), so blank lines do not shift them.
        var lines = csv.Split('\n')
            .Select((text, index) => (Row: index + 1, Text: text.Trim()))
            .Where(line => line.Text.Length > 0)
            .ToList();
        if (lines.Count == 0) return [];

        var header = lines[0].Text.Split(',').Select(h => h.Trim().ToLowerInvariant()).ToList();
        var missing = Columns.Where(c => !header.Contains(c)).ToList();
        if (missing.Count > 0)
            throw new FormatException($"The first line needs these column names: {string.Join(", ", Columns)}. Missing: {string.Join(", ", missing)}.");

        return lines.Skip(1)
            .Select(line => CheckRow(line.Row, line.Text.Split(',').Select(c => c.Trim()).ToArray(), header, serviceNames, zone))
            .ToList();
    }

    private static ImportRowResult CheckRow(int row, string[] cells, List<string> header, IReadOnlySet<string> serviceNames, TimeZoneInfo zone)
    {
        if (cells.Length != header.Count)
            return new ImportRowResult(row, "", "", "", "", "Refused", $"Expected {header.Count} fields, found {cells.Length}.");

        var patient = Cell(cells, header, "patient");
        var phone = Cell(cells, header, "phone");
        var date = Cell(cells, header, "date");
        var time = Cell(cells, header, "time");
        var service = Cell(cells, header, "service");
        var reason = Reason(patient, phone, date, time, service, serviceNames, zone);
        return new ImportRowResult(row, patient, date, time, service, reason is null ? "Ready" : "Refused", reason ?? "");
    }

    private static string? Reason(string patient, string phone, string date, string time, string service, IReadOnlySet<string> serviceNames, TimeZoneInfo zone)
    {
        if (patient.Length == 0) return "Patient name is missing.";
        var digits = phone.Count(char.IsDigit);
        if (digits < 7 || digits > 15) return "Phone number does not look right.";
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return "Date is not a real date, for example 2026-12-16.";
        if (!TimeOnly.TryParseExact(time, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
            return "Time is not a real clock time, for example 10:00.";
        // On the clock-change days a time can be missing or happen twice. Such a visit is refused, not guessed.
        var local = day.ToDateTime(clock);
        if (zone.IsInvalidTime(local)) return "This time does not exist that day, because the clocks move forward. Check it with the old system.";
        if (zone.IsAmbiguousTime(local)) return "This time happens twice that day, because the clocks move back. Check it with the old system.";
        if (!serviceNames.Contains(service)) return "Service is not one the clinic offers.";
        return null;
    }

    private static string Cell(string[] cells, List<string> header, string column) => cells[header.IndexOf(column)];
}
