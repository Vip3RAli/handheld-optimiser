using System.Globalization;
using System.IO;

namespace HandheldOptimiser.Services;

/// <summary>
/// Three facts about storage that explain problems people otherwise chase elsewhere: a nearly full
/// drive, a card the Xbox app will not install to, and whether the drive is encrypted. Each is shown
/// with a way to the Windows page that changes it. Nothing is changed here, and encryption least of
/// all: a handheld is the PC most likely to be left on a train.
/// </summary>
public static class StorageHealth
{
    private const string Group = "[Storage]";

    /// <summary>Below this much free space, Windows has little room to grow its page file under a game.</summary>
    public const long LowFreeBytes = 20L * 1024 * 1024 * 1024;

    private const string Script =
        """
        $ErrorActionPreference = 'SilentlyContinue'
        $v = Get-CimInstance -Namespace root\CIMV2\Security\MicrosoftVolumeEncryption -ClassName Win32_EncryptableVolume |
            Where-Object { $_.DriveLetter -eq $env:SystemDrive } | Select-Object -First 1
        if ($v) { Write-Output ("ENC={0}|{1}" -f $v.ProtectionStatus, $v.ConversionStatus) }
        $cs = Get-CimInstance -ClassName Win32_ComputerSystem
        if ($cs) {
            Write-Output ("RAM={0}" -f $cs.TotalPhysicalMemory)
            Write-Output ("PFAUTO={0}" -f $cs.AutomaticManagedPagefile)
        }
        $alloc = @(Get-CimInstance -ClassName Win32_PageFileUsage | Measure-Object -Property AllocatedBaseSize -Sum).Sum
        $max = @(Get-CimInstance -ClassName Win32_PageFileSetting | Measure-Object -Property MaximumSize -Sum).Sum
        Write-Output ("PFALLOC={0}" -f [int]$alloc)
        Write-Output ("PFMAX={0}" -f [int]$max)
        """;

    public static async Task<IReadOnlyList<HealthCheck>> RunAsync(PowerShellRunner runner, CancellationToken ct)
    {
        var outcome = await runner.RunScriptAsync(Script, "Read the encryption and page file state", ct, echoScript: false, logOutput: false);

        var ramBytes = ParseLong(outcome.OutputLines, "RAM=");
        var autoManaged = ParseBool(outcome.OutputLines, "PFAUTO=");
        var allocMb = ParseInt(outcome.OutputLines, "PFALLOC=");
        var maxMb = ParseInt(outcome.OutputLines, "PFMAX=");

        return
        [
            SystemDriveCheck(),
            PageFileCheck(ramBytes, autoManaged, allocMb, maxMb),
            .. CardChecks(),
            EncryptionCheck(outcome.OutputLines.FirstOrDefault(l => l.StartsWith("ENC=", StringComparison.Ordinal))?["ENC=".Length..])
        ];
    }

    private static long? ParseLong(IEnumerable<string> lines, string prefix)
    {
        var line = lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
        return line is not null && long.TryParse(line[prefix.Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static int? ParseInt(IEnumerable<string> lines, string prefix)
    {
        var line = lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
        return line is not null && int.TryParse(line[prefix.Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static bool? ParseBool(IEnumerable<string> lines, string prefix)
    {
        var line = lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal));
        return line is not null && bool.TryParse(line[prefix.Length..].Trim(), out var value)
            ? value
            : null;
    }

    public const long TightRamBytes = 14L * 1024 * 1024 * 1024;
    public const int MinRecommendedPageFileMb = 8192;
    public const int MinFixedMaxPageFileMb = 16384;

    /// <summary>
    /// Checks whether the virtual memory page file is off or too small on a shared-memory handheld (14 GB or
    /// less visible to Windows, which covers 16 GB handhelds with 2 to 8 GB assigned to the GPU).
    /// </summary>
    public static HealthCheck PageFileCheck(long? usableRamBytes, bool? autoManaged, int? allocatedMb, int? maxMb)
    {
        const string name = $"{Group} Virtual memory (page file)";

        if (usableRamBytes is null && autoManaged is null && allocatedMb is null)
        {
            return new HealthCheck { Name = name, Detail = "Windows did not say", Status = HealthStatus.Unknown };
        }

        if (allocatedMb == 0 && autoManaged == false)
        {
            return new HealthCheck
            {
                Name = name,
                Summary = "Off",
                Detail = "Windows has no page file. Games can close with \"out of memory\" errors.",
                Advice = "Turn on \"Set a larger page file (16 GB minimum)\" under Maintenance & backup > Storage, or let Windows manage it.",
                Status = HealthStatus.Warning
            };
        }

        var allocGb = (allocatedMb ?? 0) / 1024.0;
        var summary = allocatedMb is > 0 ? string.Create(CultureInfo.InvariantCulture, $"{allocGb:0.#} GB") : "Auto";

        if (usableRamBytes is <= TightRamBytes
            && (allocatedMb is < MinRecommendedPageFileMb || (autoManaged == false && maxMb is > 0 and < MinFixedMaxPageFileMb)))
        {
            return new HealthCheck
            {
                Name = name,
                Summary = summary,
                Detail = string.Create(CultureInfo.InvariantCulture,
                    $"{allocGb:0.#} GB allocated with {usableRamBytes.Value / (1024.0 * 1024 * 1024):0.#} GB RAM available to Windows. On a 16 GB handheld sharing memory with the GPU, a small page file can cause crashes or stutters in modern games."),
                Advice = "Use the opt-in \"Set a larger page file (16 GB minimum)\" tweak under Maintenance & backup > Storage.",
                Status = HealthStatus.Warning
            };
        }

        var detail = autoManaged == true
            ? string.Create(CultureInfo.InvariantCulture, $"Auto-managed by Windows ({allocGb:0.#} GB allocated).")
            : maxMb is > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{allocGb:0.#} GB allocated, up to {maxMb.Value / 1024.0:0.#} GB.")
                : string.Create(CultureInfo.InvariantCulture, $"{allocGb:0.#} GB allocated.");

        return new HealthCheck
        {
            Name = name,
            Summary = summary,
            Detail = detail,
            Status = HealthStatus.Good
        };
    }

    /// <summary>
    /// One row per card in the reader, and none when it is empty. Read through .NET: Get-Volume gives
    /// the same answer but takes two seconds to load on a ROG Ally.
    /// </summary>
    private static List<HealthCheck> CardChecks()
    {
        var checks = new List<HealthCheck>();

        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable && d.IsReady))
            {
                checks.Add(CardCheck(drive.Name.TrimEnd('\\'), drive.DriveFormat));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A card pulled out part way through. It has no row, which is true by then.
        }

        return checks;
    }

    private static HealthCheck SystemDriveCheck()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        try
        {
            var drive = new DriveInfo(root);
            return FreeSpaceCheck(root.TrimEnd('\\'), drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new HealthCheck
            {
                Name = $"{Group} Free space on {root.TrimEnd('\\')}",
                Detail = "Windows did not say",
                Status = HealthStatus.Unknown
            };
        }
    }

    public static HealthCheck FreeSpaceCheck(string drive, long freeBytes, long totalBytes)
    {
        const double gb = 1024.0 * 1024 * 1024;
        var low = freeBytes < LowFreeBytes;

        return new HealthCheck
        {
            Name = $"{Group} Free space on {drive}",
            Detail = string.Create(CultureInfo.InvariantCulture, $"{freeBytes / gb:0} GB free of {totalBytes / gb:0} GB"),
            Used = totalBytes > 0 ? Math.Clamp(1 - (double)freeBytes / totalBytes, 0, 1) : null,
            Status = low ? HealthStatus.Warning : HealthStatus.Good,
            Advice = low
                ? "When a game needs more memory than the handheld has, Windows makes room on this drive. " +
                  "With little free it cannot, and games can close with \"out of memory\" errors. Updates " +
                  "need room too."
                : null,
            OpenText = low ? "Open in Settings" : null,
            OpenUri = low ? "ms-settings:storagesense" : null
        };
    }

    /// <summary>A card's row, from its drive ("D:") and the file system it is formatted with.</summary>
    public static HealthCheck CardCheck(string drive, string fileSystem)
    {
        var ntfs = fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);

        return new HealthCheck
        {
            Name = $"{Group} Card in {drive}",
            Detail = ntfs
                ? "Every launcher can install games to it."
                : "The Xbox app only installs games to cards formatted as NTFS. Steam and the other launchers work as it is.",
            Summary = fileSystem,
            Status = HealthStatus.Info,
            Advice = ntfs ? null : "Formatting a card erases it, so copy off anything you want to keep first."
        };
    }

    /// <summary>
    /// From Windows' own two numbers for the system drive. Protection: 0 off, 1 on. Conversion: 0 not
    /// encrypted, 1 encrypted, 2 and above part way. A drive can be encrypted with protection still
    /// off, which is how Windows leaves it until someone signs in with a Microsoft account.
    /// </summary>
    public static HealthCheck EncryptionCheck(string? status)
    {
        const string name = $"{Group} Device encryption";

        var parts = status?.Split('|') ?? [];
        var protection = parts.Length == 2 ? parts[0].Trim() : null;
        var conversion = parts.Length == 2 ? parts[1].Trim() : null;

        (string Summary, string Detail)? found = (protection, conversion) switch
        {
            ("1", _) => ("On",
                "If the handheld is lost or stolen, nobody who finds it can read the drive or the logins saved on it. " +
                "It costs some drive speed."),
            ("0", "0") => ("Off",
                "Anyone who takes the drive out can read it, saved logins included."),
            ("0", "1") => ("Not protected yet",
                "The drive is encrypted, but Windows only finishes switching protection on when you sign in " +
                "with a Microsoft account."),
            ("0", _) => ("Changing",
                "Part way through being switched on or off."),
            _ => null
        };

        return found is not var (summary, detail)
            ? new HealthCheck { Name = name, Detail = "Windows did not say", Status = HealthStatus.Unknown }
            : new HealthCheck
            {
                Name = name,
                Detail = detail,
                Summary = summary,
                Status = HealthStatus.Info,
                OpenText = "Open in Settings",
                OpenUri = "ms-settings:deviceencryption"
            };
    }
}
