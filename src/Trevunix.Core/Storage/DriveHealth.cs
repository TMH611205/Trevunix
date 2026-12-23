using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Trevunix.Core.SystemInfo;

namespace Trevunix.Core.Storage;

public enum HealthState
{
    Healthy,
    Warning,
    Unhealthy,
    Unknown,
}

public sealed record DiskHealth(
    string Name,
    string MediaType,
    string BusType,
    long SizeBytes,
    HealthState Health,
    int? TemperatureC,
    int? WearPercent,
    long? PowerOnHours,
    long? ReadErrors,
    long? WriteErrors
);

/// <summary>Physical disk health from the Windows storage stack (Get-PhysicalDisk and its reliability counters).</summary>
public static class DriveHealth
{
    private const string Script =
        "[Console]::OutputEncoding=[Text.Encoding]::UTF8;"
        + "Get-PhysicalDisk | ForEach-Object { $r = $_ | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue;"
        + "[pscustomobject]@{ Name=$_.FriendlyName; Media=[string]$_.MediaType; Bus=[string]$_.BusType;"
        + "Size=[int64]$_.Size; Health=[string]$_.HealthStatus; Temp=$r.Temperature; Wear=$r.Wear;"
        + "Hours=$r.PowerOnHours; ReadErr=$r.ReadErrorsTotal; WriteErr=$r.WriteErrorsTotal } } | "
        + "ConvertTo-Json -Compress";

    /// <summary>What Windows calls the BusType codes, in order (Storage.types.ps1xml).</summary>
    private static readonly string[] BusNames =
    [
        "Unknown",
        "SCSI",
        "ATAPI",
        "ATA",
        "1394",
        "SSA",
        "Fibre Channel",
        "USB",
        "RAID",
        "iSCSI",
        "SAS",
        "SATA",
        "SD",
        "MMC",
        "Virtual",
        "File Backed Virtual",
        "Spaces",
        "NVMe",
        "SCM",
        "UFS",
    ];

    public static async Task<IReadOnlyList<DiskHealth>> ReadAsync(CancellationToken ct = default)
    {
        // The same data as the script, without the seconds of CPU time PowerShell needs to start.
        // The script is left for PCs where .NET cannot use WMI (see Wmi).
        var disks = await Task.Run(ReadWmi, ct);
        return disks.Count > 0 ? disks : await ReadPowerShellAsync(ct);
    }

    private static IReadOnlyList<DiskHealth> ReadWmi() =>
        [
            .. Wmi.Query("SELECT * FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage")
                .Select(disk =>
                {
                    var counters = Wmi.Related(disk, "MSFT_StorageReliabilityCounter")
                        .FirstOrDefault();
                    return FromWmi(name => disk[name], name => counters?[name]);
                }),
        ];

    internal static DiskHealth FromWmi(Func<string, object?> disk, Func<string, object?> counters)
    {
        static long? Number(object? value) =>
            long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var number)
                ? number
                : null;

        var bus = (int)(Number(disk("BusType")) ?? 0);
        return new DiskHealth(
            disk("FriendlyName") as string ?? "",
            Number(disk("MediaType")) switch
            {
                3 => "HDD",
                4 => "SSD",
                5 => "SCM",
                _ => "Unspecified",
            },
            bus < BusNames.Length ? BusNames[bus] : BusNames[0],
            Number(disk("Size")) ?? 0,
            ParseHealth(disk("HealthStatus")?.ToString() ?? ""),
            (int?)Number(counters("Temperature")) is { } t and > 0 ? t : null,
            (int?)Number(counters("Wear")),
            Number(counters("PowerOnHours")),
            Number(counters("ReadErrorsTotal")),
            Number(counters("WriteErrorsTotal"))
        );
    }

    private static async Task<IReadOnlyList<DiskHealth>> ReadPowerShellAsync(CancellationToken ct)
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", Script })
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return Parse(output);
    }

    internal static IReadOnlyList<DiskHealth> Parse(string json)
    {
        json = json.Trim();
        if (json.Length == 0)
            return [];

        using var doc = JsonDocument.Parse(json);
        var items =
            doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];

        return items
            .Select(i => new DiskHealth(
                Text(i, "Name"),
                Text(i, "Media"),
                Text(i, "Bus"),
                Number(i, "Size") ?? 0,
                ParseHealth(Text(i, "Health")),
                (int?)Number(i, "Temp") is { } t and > 0 ? t : null,
                (int?)Number(i, "Wear"),
                Number(i, "Hours"),
                Number(i, "ReadErr"),
                Number(i, "WriteErr")
            ))
            .ToList();
    }

    private static HealthState ParseHealth(string text) =>
        text switch
        {
            "Healthy" or "0" => HealthState.Healthy,
            "Warning" or "1" => HealthState.Warning,
            "Unhealthy" or "2" => HealthState.Unhealthy,
            _ => HealthState.Unknown,
        };

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                _ => "",
            }
            : "";

    private static long? Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt64(out var n)
            ? n
            : null;
}
