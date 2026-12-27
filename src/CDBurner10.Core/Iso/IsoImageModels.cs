using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using CDBurner10.Core.Burning;

namespace CDBurner10.Core.Iso;

[Flags]
public enum IsoFileSystemFlags
{
    None = 0,
    Iso9660 = 1 << 0,
    Joliet = 1 << 1,
    RockRidge = 1 << 2,
    Udf = 1 << 3,
    ElTorito = 1 << 4
}

public readonly record struct IsoFileExtent(long Offset, long Length);

public sealed record IsoBootEntry(
    int Index,
    bool IsDefault,
    bool IsBootable,
    int PlatformId,
    BootEmulationType EmulationType,
    int LoadSegment,
    int SectorCount,
    uint LoadRba,
    long SizeBytes,
    string SectionLabel = "")
{
    public string PlatformDisplay => PlatformId switch
    {
        0 => "80x86 (BIOS)",
        1 => "PowerPC",
        2 => "Mac",
        0xEF => "UEFI (EFI)",
        _ => $"0x{PlatformId:X2}"
    };

    public string EmulationDisplay => EmulationType switch
    {
        BootEmulationType.NoEmulation => "No Emulation",
        BootEmulationType.Floppy144 => "Floppy 1.44 MB",
        BootEmulationType.Floppy288 => "Floppy 2.88 MB",
        BootEmulationType.HardDisk => "Hard Disk",
        _ => EmulationType.ToString()
    };
}

public sealed record IsoBootCatalog(
    uint CatalogLba,
    IReadOnlyList<IsoBootEntry> Entries)
{
    public int BootableCount => Entries.Count(e => e.IsBootable);
    public bool HasMultipleBootEntries => BootableCount > 1;
    public IsoBootEntry? PrimaryEntry => Entries.FirstOrDefault(e => e.IsDefault && e.IsBootable)
        ?? Entries.FirstOrDefault(e => e.IsBootable);
}

public sealed record IsoVolumeInfo(
    string VolumeLabel,
    string Publisher,
    string Application,
    string SystemId,
    string Preparer,
    int BlockSize,
    long VolumeSpaceSize,
    IsoFileSystemFlags FileSystems,
    bool IsUdfOnly,
    UdfVersion DetectedUdfVersion,
    IsoBootCatalog? BootCatalog)
{
    public bool HasIso9660 => (FileSystems & IsoFileSystemFlags.Iso9660) != 0;
    public bool HasJoliet => (FileSystems & IsoFileSystemFlags.Joliet) != 0;
    public bool HasRockRidge => (FileSystems & IsoFileSystemFlags.RockRidge) != 0;
    public bool HasUdf => (FileSystems & IsoFileSystemFlags.Udf) != 0;
    public bool HasElTorito => (FileSystems & IsoFileSystemFlags.ElTorito) != 0;

    public string FileSystemsDisplay
    {
        get
        {
            var parts = new List<string>();
            if (HasIso9660) parts.Add("ISO9660");
            if (HasJoliet) parts.Add("Joliet");
            if (HasRockRidge) parts.Add("Rock Ridge");
            if (HasUdf) parts.Add($"UDF {DetectedUdfVersion.ToString().TrimStart('V').Replace('_', '.')}");
            if (HasElTorito) parts.Add("El Torito");
            return parts.Count == 0 ? "ISO9660" : string.Join(" / ", parts);
        }
    }
}
