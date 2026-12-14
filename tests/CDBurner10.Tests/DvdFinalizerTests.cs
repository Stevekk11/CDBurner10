using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;

namespace CDBurner10.Tests;

public sealed class DvdFinalizerTests
{
    private const int SectorSize = DvdFinalizerService.SectorSize;

    [Theory]
    [InlineData("Malý princ", "MALY_PRINC")]
    [InlineData("Planeta YÓ, Kavčí hory!", "PLANETA_YO_KAVCI_HORY")]
    [InlineData("  cars-2.dvd  ", "CARS_2_DVD")]
    [InlineData("", "DVD_VIDEO")]
    [InlineData("   ", "DVD_VIDEO")]
    [InlineData("A_VERY_LONG_VOLUME_LABEL_EXCEEDING_THIRTY_TWO_CHARS_12345", "A_VERY_LONG_VOLUME_LABEL_EXCEEDI")]
    public void SanitizeVolumeLabel_ProducesValidIsoUdfLabel(string input, string expected)
    {
        Assert.Equal(expected, DvdFinalizerService.SanitizeVolumeLabel(input));
    }

    [Fact]
    public void TryExtractLgTitleLabel_DecodesUtf16BeTitleFromLgMetadataSector()
    {
        var trackHead = new byte[2 * SectorSize];
        // Sector 1 starts with LG\0\0
        trackHead[SectorSize + 0] = (byte)'L';
        trackHead[SectorSize + 1] = (byte)'G';
        // Entry 1 at 0x110 with marker 03 F2 00 00 followed by UTF-16BE "MALY PRINC"
        int off = SectorSize + 0x110;
        trackHead[off + 0x16] = 0x03;
        trackHead[off + 0x17] = 0xF2;
        trackHead[off + 0x18] = 0x00;
        trackHead[off + 0x19] = 0x00;
        byte[] titleBytes = Encoding.BigEndianUnicode.GetBytes("MALY PRINC");
        titleBytes.CopyTo(trackHead, off + 0x1A);

        string? label = DvdFinalizerService.TryExtractLgTitleLabel(trackHead);
        Assert.Equal("MALY PRINC", label);
    }

    [Fact]
    public void BuildFinalizationImages_FiveTitleLgDisc_SplitsLargeVobAndValidatesCleanly()
    {
        var analysis = CreateSyntheticAnalysis(
            titles:
            [
                MakeSyntheticTitle(1, ifoLba: 1536,    ifoSecs: 16, vobLba: 1840,    vobSecs: 422637, bupLba: 424496,  chapters: 6),
                MakeSyntheticTitle(2, ifoLba: 424544,  ifoSecs: 19, vobLba: 424848,  vobSecs: 529345, bupLba: 954224,  chapters: 7),
                MakeSyntheticTitle(3, ifoLba: 954288,  ifoSecs: 17, vobLba: 954592,  vobSecs: 464366, bupLba: 1418976, chapters: 7),
                MakeSyntheticTitle(4, ifoLba: 1419040, ifoSecs: 17, vobLba: 1419344, vobSecs: 461633, bupLba: 1881008, chapters: 7),
                MakeSyntheticTitle(5, ifoLba: 1881072, ifoSecs: 14, vobLba: 1881376, vobSecs: 350954, bupLba: 2232352, chapters: 5),
            ],
            trailingTrackNum: 12,
            trailingStartLba: 2232400,
            trailingFreeSectors: 65488);

        var images = DvdFinalizerService.BuildFinalizationImages(analysis, "Malý princ", new DateTime(2012, 12, 3, 16, 48, 0, DateTimeKind.Utc));

        Assert.Equal(1520 * SectorSize, images.Track1Image.Length);
        Assert.NotNull(images.TrailingAvdpImage);
        Assert.Equal(16 * SectorSize, images.TrailingAvdpImage!.Length);
        Assert.Equal(2232416, images.TotalDiscSectors);

        // 2 (VIDEO_TS.IFO/BUP) + 5*3 + 1 (VTS_02_2.VOB) = 18 files
        Assert.Equal(18, images.Files.Count);

        var vts2Part1 = Assert.Single(images.Files, f => f.FileName == "VTS_02_1.VOB");
        var vts2Part2 = Assert.Single(images.Files, f => f.FileName == "VTS_02_2.VOB");
        Assert.Equal(424848, vts2Part1.StartLba);
        Assert.Equal((long)DvdFinalizerService.MaxVobSectors * SectorSize, vts2Part1.SizeBytes);
        Assert.Equal(424848 + DvdFinalizerService.MaxVobSectors, vts2Part2.StartLba);
        Assert.Equal((529345L - DvdFinalizerService.MaxVobSectors) * SectorSize, vts2Part2.SizeBytes);

        // IFO and BUP must be identical and in separate 16-sector ECC blocks
        var vmgIfo = images.Files.Single(f => f.FileName == "VIDEO_TS.IFO");
        var vmgBup = images.Files.Single(f => f.FileName == "VIDEO_TS.BUP");
        Assert.Equal(0, vmgIfo.StartLba % 16);
        Assert.Equal(0, vmgBup.StartLba % 16);
        Assert.True(vmgBup.StartLba - vmgIfo.StartLba >= 16);
        Assert.True(images.Track1Image.AsSpan(vmgIfo.StartLba * SectorSize, (int)vmgIfo.SizeBytes)
            .SequenceEqual(images.Track1Image.AsSpan(vmgBup.StartLba * SectorSize, (int)vmgBup.SizeBytes)));

        // Verify TT_SRPT in sector 1 of VIDEO_TS.IFO
        var ttSrpt = images.Track1Image.AsSpan((vmgIfo.StartLba + 1) * SectorSize, SectorSize);
        Assert.Equal((ushort)5, BinaryPrimitives.ReadUInt16BigEndian(ttSrpt[..2]));
        Assert.Equal(1536u, BinaryPrimitives.ReadUInt32BigEndian(ttSrpt.Slice(8 + 8, 4)));
        Assert.Equal(1881072u, BinaryPrimitives.ReadUInt32BigEndian(ttSrpt.Slice(8 + 4 * 12 + 8, 4)));

        // Verify libdvdread-8.dll opens the built filesystem cleanly if present
        VerifyWithLibDvdReadIfAvailable(images, analysis);
    }

    [Fact]
    public void BuildFinalizationImages_WithPlayAllTitle_CreatesCombinedLongestTitleAndValidatesWithLibDvdRead()
    {
        var analysis = CreateSyntheticAnalysis(
            titles:
            [
                MakeSyntheticTitle(1, ifoLba: 1536,    ifoSecs: 16, vobLba: 1840,    vobSecs: 422637, bupLba: 424496,  chapters: 6),
                MakeSyntheticTitle(2, ifoLba: 424544,  ifoSecs: 19, vobLba: 424848,  vobSecs: 529345, bupLba: 954224,  chapters: 7),
                MakeSyntheticTitle(3, ifoLba: 954288,  ifoSecs: 17, vobLba: 954592,  vobSecs: 464366, bupLba: 1418976, chapters: 7),
                MakeSyntheticTitle(4, ifoLba: 1419040, ifoSecs: 17, vobLba: 1419344, vobSecs: 461633, bupLba: 1881008, chapters: 7),
                MakeSyntheticTitle(5, ifoLba: 1881072, ifoSecs: 14, vobLba: 1881376, vobSecs: 350954, bupLba: 2232352, chapters: 5),
            ],
            trailingTrackNum: 12,
            trailingStartLba: 2232400,
            trailingFreeSectors: 65488);

        var images = DvdFinalizerService.BuildFinalizationImages(
            analysis,
            "Malý princ",
            new DateTime(2012, 12, 3, 16, 48, 0, DateTimeKind.Utc),
            includePlayAllTitle: true);

        var vmgIfo = images.Files.Single(f => f.FileName == "VIDEO_TS.IFO");
        var paIfo = images.Files.Single(f => f.FileName == "VTS_06_0.IFO");
        var paBup = images.Files.Single(f => f.FileName == "VTS_06_0.BUP");

        Assert.Equal(0, paIfo.StartLba % 16);
        Assert.Equal(0, paBup.StartLba % 16);
        Assert.True(paBup.StartLba - paIfo.StartLba >= 16);
        Assert.True(images.Track1Image.AsSpan(paIfo.StartLba * SectorSize, (int)paIfo.SizeBytes)
            .SequenceEqual(images.Track1Image.AsSpan(paBup.StartLba * SectorSize, (int)paBup.SizeBytes)));

        // TT_SRPT must list 6 titles, with Title 6 pointing to VTS_06_0.IFO
        var ttSrpt = images.Track1Image.AsSpan((vmgIfo.StartLba + 1) * SectorSize, SectorSize);
        Assert.Equal((ushort)6, BinaryPrimitives.ReadUInt16BigEndian(ttSrpt[..2]));
        Assert.Equal((byte)6, ttSrpt[8 + 5 * 12 + 6]);
        Assert.Equal((uint)paIfo.StartLba, BinaryPrimitives.ReadUInt32BigEndian(ttSrpt.Slice(8 + 5 * 12 + 8, 4)));

        // Play All VOB aliases must match total VOB bytes without duplicating data
        var paVobs = images.Files
            .Where(f => f.FileName.StartsWith("VTS_06_", StringComparison.Ordinal) && f.FileName.EndsWith(".VOB", StringComparison.Ordinal))
            .OrderBy(f => f.FileName, StringComparer.Ordinal)
            .ToList();
        Assert.InRange(paVobs.Count, 1, 9);
        Assert.Equal(analysis.TotalWrittenBytes, paVobs.Sum(v => v.SizeBytes));

        // Verify VTS_06_0.IFO PGC playback time = sum of 5 * 25min = 02:05:00 (BCD 02 05 00)
        var paIfoSpan = images.Track1Image.AsSpan(paIfo.StartLba * SectorSize, (int)paIfo.SizeBytes);
        uint pgcitSec = BinaryPrimitives.ReadUInt32BigEndian(paIfoSpan.Slice(0xCC, 4));
        int pgcitOff = (int)pgcitSec * SectorSize;
        int pgcOff = pgcitOff + (int)BinaryPrimitives.ReadUInt32BigEndian(paIfoSpan.Slice(pgcitOff + 12, 4));
        Assert.Equal(0x02, paIfoSpan[pgcOff + 4]);
        Assert.Equal(0x05, paIfoSpan[pgcOff + 5]);
        Assert.Equal(0x00, paIfoSpan[pgcOff + 6]);

        // Verify libdvdread-8.dll opens both VMG (title 0) and Play All VTS (title 6)
        VerifyWithLibDvdReadIfAvailable(images, analysis, expectedPlayAllTitle: 6);
    }

    [Fact]
    public void BuildFinalizationImages_SingleTitleWithPlayAllEnabled_DoesNotAddRedundantTitle()
    {
        var analysis = CreateSyntheticAnalysis(
            titles: [MakeSyntheticTitle(1, ifoLba: 1536, ifoSecs: 16, vobLba: 1840, vobSecs: 50000, bupLba: 51856, chapters: 4)],
            trailingTrackNum: 4,
            trailingStartLba: 52000,
            trailingFreeSectors: 10000);

        var images = DvdFinalizerService.BuildFinalizationImages(analysis, "SINGLE_TITLE", includePlayAllTitle: true);

        Assert.DoesNotContain(images.Files, f => f.FileName.StartsWith("VTS_02_", StringComparison.Ordinal));
        var vmgIfo = images.Files.Single(f => f.FileName == "VIDEO_TS.IFO");
        var ttSrpt = images.Track1Image.AsSpan((vmgIfo.StartLba + 1) * SectorSize, SectorSize);
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16BigEndian(ttSrpt[..2]));
    }

    [Fact]
    public void BuildFinalizationImages_FourGigabyteVob_SplitsIntoFiveContiguousFilesUnderOneGiB()
    {
        var analysis = CreateSyntheticAnalysis(
            titles:
            [
                MakeSyntheticTitle(1, ifoLba: 1536,  ifoSecs: 8,  vobLba: 1840,  vobSecs: 49500,   bupLba: 51400,   chapters: 2),
                MakeSyntheticTitle(2, ifoLba: 51488, ifoSecs: 41, vobLba: 51792, vobSecs: 2157248, bupLba: 2209056, chapters: 26),
            ],
            trailingTrackNum: 7,
            trailingStartLba: 2209120,
            trailingFreeSectors: 88000);

        var images = DvdFinalizerService.BuildFinalizationImages(analysis, "CARS_2");

        var vts2Vobs = images.Files
            .Where(f => f.FileName.StartsWith("VTS_02_", StringComparison.Ordinal) && f.FileName.EndsWith(".VOB", StringComparison.Ordinal))
            .OrderBy(f => f.FileName, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(5, vts2Vobs.Count);
        Assert.All(vts2Vobs, f => Assert.True(f.SizeBytes <= 0x3FFFFFFF));
        Assert.Equal(2157248L * SectorSize, vts2Vobs.Sum(f => f.SizeBytes));

        // Verify exact contiguity across all 5 VOB slices
        int expectedLba = 51792;
        foreach (var vob in vts2Vobs)
        {
            Assert.Equal(expectedLba, vob.StartLba);
            expectedLba += (int)(vob.SizeBytes / SectorSize);
        }
    }

    [Fact]
    public void BuildFinalizationImages_NoTrailingTrack_OmitsTrailingAvdpAndValidates()
    {
        var analysis = CreateSyntheticAnalysis(
            titles: [MakeSyntheticTitle(1, ifoLba: 1536, ifoSecs: 16, vobLba: 1840, vobSecs: 10000, bupLba: 11856, chapters: 3)],
            trailingTrackNum: 0,
            trailingStartLba: 0,
            trailingFreeSectors: 0);

        var images = DvdFinalizerService.BuildFinalizationImages(analysis, "SINGLE_TITLE");

        Assert.Null(images.TrailingAvdpImage);
        Assert.Equal(11856 + 16, images.TotalDiscSectors);
        DvdFinalizerService.ValidateFinalizationImages(images);
    }

    [Fact]
    public void BuildFinalizationImages_TwentyTitles_HandlesMultiSectorDirectoriesAndAtrt()
    {
        var titles = new List<DiscoveredVtsTitle>();
        int cursor = 1536;
        for (int i = 1; i <= 20; i++)
        {
            int ifoLba = cursor;
            int vobLba = ifoLba + 304;
            int vobSecs = 5000;
            int bupLba = vobLba + vobSecs + 16;
            titles.Add(MakeSyntheticTitle(i, ifoLba, 16, vobLba, vobSecs, bupLba, chapters: 4));
            cursor = bupLba + 48;
        }

        var analysis = CreateSyntheticAnalysis(titles, trailingTrackNum: 42, trailingStartLba: cursor + 32, trailingFreeSectors: 1024);
        var images = DvdFinalizerService.BuildFinalizationImages(analysis, "TWENTY_TITLES");

        Assert.Equal(2 + 20 * 3, images.Files.Count);
        Assert.True(images.VideoTsIfoLba >= 304);
        Assert.True(images.VideoTsBupLba > images.VideoTsIfoLba);
        DvdFinalizerService.ValidateFinalizationImages(images);
    }

    [Fact]
    public void BuildFinalizationImages_WhenCannotFinalize_ThrowsInvalidOperationException()
    {
        var alreadyFinalized = UnfinalizedDiscAnalysis.Empty("E", "This disc is already finalized.");
        var ex = Assert.Throws<InvalidOperationException>(() => DvdFinalizerService.BuildFinalizationImages(alreadyFinalized));
        Assert.Contains("already finalized", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static DiscoveredVtsTitle MakeSyntheticTitle(int num, int ifoLba, int ifoSecs, int vobLba, int vobSecs, int bupLba, int chapters)
    {
        var ifo = new byte[ifoSecs * SectorSize];
        "DVDVIDEO-VTS"u8.CopyTo(ifo.AsSpan(0, 12));
        BinaryPrimitives.WriteUInt32BigEndian(ifo.AsSpan(0x1C, 4), (uint)(ifoSecs - 1));
        BinaryPrimitives.WriteUInt16BigEndian(ifo.AsSpan(0x20, 2), 0x0011);
        BinaryPrimitives.WriteUInt32BigEndian(ifo.AsSpan(0xC4, 4), (uint)(vobLba - ifoLba));
        BinaryPrimitives.WriteUInt16BigEndian(ifo.AsSpan(0x200, 2), 0x5008); // PAL 704x576 4:3 MPEG-2
        BinaryPrimitives.WriteUInt16BigEndian(ifo.AsSpan(0x202, 2), 1);

        return new DiscoveredVtsTitle(
            TitleNumber: num,
            IfoTrackNumber: num * 2,
            VobTrackNumber: num * 2 + 1,
            IfoStartLba: ifoLba,
            IfoSectorCount: ifoSecs,
            VobStartLba: vobLba,
            VobSectorCount: vobSecs,
            BupStartLba: bupLba,
            ChapterCount: chapters,
            CellCount: chapters * 2,
            Duration: TimeSpan.FromMinutes(25),
            VideoFormat: "PAL 704×576 4:3 MPEG-2",
            AudioFormat: "AC-3 2ch",
            RawIfoBytes: ifo);
    }

    private static UnfinalizedDiscAnalysis CreateSyntheticAnalysis(
        IReadOnlyList<DiscoveredVtsTitle> titles,
        int trailingTrackNum,
        int trailingStartLba,
        int trailingFreeSectors) =>
        new(
            DriveLetter: "E",
            HasDisc: true,
            MediaProfile: 0x0011,
            MediaProfileName: "DVD-R Sequential",
            DiscStatus: 1,
            LastSessionStatus: 1,
            DiscStatusText: "Unfinalized (Incomplete / Appendable)",
            IsLgRecorderDisc: true,
            SuggestedVolumeLabel: "DVD_VIDEO",
            Track1StartLba: 0,
            Track1FreeSectors: 1520,
            Track1IsBlankReserved: true,
            TrailingTrackNumber: trailingTrackNum,
            TrailingTrackStartLba: trailingStartLba,
            TrailingTrackFreeSectors: trailingFreeSectors,
            Titles: titles,
            TotalWrittenBytes: titles.Sum(t => t.TotalVobBytes),
            FreeBytes: (long)trailingFreeSectors * SectorSize,
            CanFinalize: true,
            BlockingReason: string.Empty);

    [DllImport("libdvdread-8.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr DVDOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libdvdread-8.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void DVDClose(IntPtr dvd);

    [DllImport("libdvdread-8.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int DVDUDFVolumeInfo(IntPtr dvd, byte[] volid, uint volidSize, byte[] volsetid, uint volsetidSize);

    [DllImport("libdvdread-8.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int DVDISOVolumeInfo(IntPtr dvd, byte[] volid, uint volidSize, byte[] volsetid, uint volsetidSize);

    [DllImport("libdvdread-8.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern uint UDFFindFile(IntPtr dvd, [MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out uint filesize);

    [DllImport("libdvdread-8.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr ifoOpen(IntPtr dvd, int title);

    [DllImport("libdvdread-8.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ifoClose(IntPtr ifo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        Microsoft.Win32.SafeHandles.SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private static void VerifyWithLibDvdReadIfAvailable(FinalizationImages images, UnfinalizedDiscAnalysis analysis, int? expectedPlayAllTitle = null)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "libdvdread-8.dll")))
            return;

        string tmpIso = Path.Combine(Path.GetTempPath(), $"cdburner10_finalize_test_{Guid.NewGuid():N}.img");
        try
        {
            // Write compact NTFS sparse image (only Track 1 + Track 12) for fast libdvdread validation
            using (var fs = new FileStream(tmpIso, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                const uint FSCTL_SET_SPARSE = 0x000900C4;
                bool isSparse = DeviceIoControl(fs.SafeFileHandle, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                fs.Write(images.Track1Image, 0, images.Track1Image.Length);
                if (isSparse && images.TrailingAvdpImage is not null)
                {
                    fs.Seek((long)images.TrailingStartLba * SectorSize, SeekOrigin.Begin);
                    fs.Write(images.TrailingAvdpImage, 0, images.TrailingAvdpImage.Length);
                }
            }

            IntPtr dvd = DVDOpen(tmpIso);
            Assert.NotEqual(IntPtr.Zero, dvd);
            try
            {
                var udfVol = new byte[64];
                var volSet = new byte[128];
                Assert.Equal(0, DVDUDFVolumeInfo(dvd, udfVol, (uint)udfVol.Length, volSet, (uint)volSet.Length));
                Assert.Equal("MALY_PRINC", Encoding.ASCII.GetString(udfVol).TrimEnd('\0'));

                var isoVol = new byte[64];
                Assert.Equal(0, DVDISOVolumeInfo(dvd, isoVol, (uint)isoVol.Length, volSet, (uint)volSet.Length));
                Assert.Equal("MALY_PRINC", Encoding.ASCII.GetString(isoVol).TrimEnd('\0'));

                uint vts2Part2Size;
                uint vts2Part2Lba = UDFFindFile(dvd, "/VIDEO_TS/VTS_02_2.VOB", out vts2Part2Size);
                Assert.Equal((uint)(424848 + DvdFinalizerService.MaxVobSectors), vts2Part2Lba);
                Assert.Equal((uint)((529345 - DvdFinalizerService.MaxVobSectors) * SectorSize), vts2Part2Size);

                // Open our synthesized VIDEO_TS.IFO (VMG = title 0) via libdvdread!
                IntPtr vmg = ifoOpen(dvd, 0);
                Assert.NotEqual(IntPtr.Zero, vmg);
                ifoClose(vmg);

                if (expectedPlayAllTitle is int paTitle)
                {
                    uint paVob1Lba = UDFFindFile(dvd, $"/VIDEO_TS/VTS_{paTitle:00}_1.VOB", out uint paVob1Size);
                    Assert.NotEqual(0u, paVob1Lba);
                    Assert.True(paVob1Size > 0);

                    IntPtr paVts = ifoOpen(dvd, paTitle);
                    Assert.NotEqual(IntPtr.Zero, paVts);
                    ifoClose(paVts);
                }
            }
            finally
            {
                DVDClose(dvd);
            }
        }
        finally
        {
            for (int i = 0; i < 5 && File.Exists(tmpIso); i++)
            {
                try { File.Delete(tmpIso); break; }
                catch (IOException) { Thread.Sleep(50); }
                catch (UnauthorizedAccessException) { Thread.Sleep(50); }
            }
        }
    }
}
