using System.Buffers.Binary;
using System.Text;
using CDBurner10.Core.Burning;

namespace CDBurner10.Core.Native;

/// <summary>
/// Parses raw MMC/SCSI optical media identification responses:
/// CD-R/RW ATIP (READ TOC/PMA/ATIP format 0x04), DVD+R/+RW ADIP (READ DISC STRUCTURE format 0x11),
/// DVD-R/-RW pre-pit lead-in (READ DISC STRUCTURE format 0x0E), and BD-R/-RE Disc Information (media type 0x01 format 0x00).
/// </summary>
internal static class DiscMediaIdParser
{
    private static readonly (byte Min, byte Sec, byte FrameSubBlock, string Manufacturer)[] CdAtipSubBlockTable =
    [
        (97, 15, 0, "Philips Components"),
        (97, 15, 1, "Ritek Co."),
        (97, 15, 2, "Mitsubishi Chemical Corp."),
        (97, 15, 3, "CMC Magnetics Corp."),
        (97, 16, 0, "GigaStorage Corp."),
        (97, 17, 0, "Moser Baer India Ltd."),
        (97, 18, 0, "Prodisc Technology Inc."),
        (97, 21, 3, "BestMedia Co., Ltd."),
        (97, 21, 4, "Multi Media Masters & Machinery SA"),
        (97, 22, 0, "Daxon Technology Inc."),
        (97, 22, 6, "TDK Corp."),
        (97, 23, 0, "Matsushita Electric Industrial Co., Ltd."),
        (97, 24, 0, "Taiyo Yuden Co., Ltd."),
        (97, 24, 1, "Sony Corp."),
        (97, 24, 2, "Hitachi Maxell, Ltd."),
        (97, 25, 2, "Kodak Japan Ltd."),
        (97, 25, 3, "Infodisc Technology Co., Ltd."),
        (97, 26, 0, "Fornet International Pte Ltd."),
        (97, 26, 1, "Postech Corp."),
        (97, 26, 2, "SKC Co., Ltd."),
        (97, 26, 3, "Fuji Photo Film Co., Ltd."),
        (97, 26, 5, "Lead Data Inc."),
        (97, 26, 6, "CMC Magnetics Corp."),
        (97, 27, 0, "Ricoh Co., Ltd."),
        (97, 27, 1, "Plasmon Data Systems Ltd."),
        (97, 27, 2, "Princo Corp."),
        (97, 27, 3, "Pioneer Video Corp."),
        (97, 27, 4, "Kodak Japan Ltd."),
        (97, 27, 5, "Multi Media Masters & Machinery SA"),
        (97, 27, 6, "Mitsui Chemicals, Inc."),
        (97, 28, 0, "Digital Storage Technology Co., Ltd."),
        (97, 28, 1, "GigaStorage Corp."),
        (97, 28, 2, "Prodisc Technology Inc."),
        (97, 28, 3, "GigaStorage Corp."),
        (97, 28, 4, "Taroko Optical Storage"),
        (97, 28, 5, "King Pro Mediatech"),
        (97, 29, 0, "Taiyo Yuden Co., Ltd."),
        (97, 29, 3, "Ritek Co."),
        (97, 31, 0, "Ritek Co."),
        (97, 32, 0, "TDK Corp."),
        (97, 32, 1, "Sony Corp."),
        (97, 34, 2, "Mitsubishi Chemical Corp."),
        (97, 45, 0, "Optical Disc Manufacturing Equipment"),
        (96, 43, 3, "Acer Media Technology"),
    ];

    private static readonly (string Prefix, string Manufacturer)[] MidVendorPrefixes =
    [
        ("CMC MAG", "CMC Magnetics Corp."),
        ("CMCMAG", "CMC Magnetics Corp."),
        ("MCC", "Mitsubishi Chemical Corp."),
        ("MKM", "Mitsubishi Kagaku Media Co., Ltd."),
        ("YUDEN", "Taiyo Yuden Co., Ltd."),
        ("TYG", "Taiyo Yuden Co., Ltd."),
        ("RITEK", "Ritek Co."),
        ("RICOHJPN", "Ricoh Co., Ltd."),
        ("RICOH", "Ricoh Co., Ltd."),
        ("VERBAT", "Verbatim"),
        ("TDKBLD", "TDK Corp."),
        ("TDK", "TDK Corp."),
        ("SONY", "Sony Corp."),
        ("MAXELL", "Hitachi Maxell, Ltd."),
        ("MXL", "Hitachi Maxell, Ltd."),
        ("PRODISC", "Prodisc Technology Inc."),
        ("OPTODISC", "Optodisc Technology Corp."),
        ("OPTOD", "Optodisc Technology Corp."),
        ("MBIPG", "Moser Baer India Ltd."),
        ("MBI", "Moser Baer India Ltd."),
        ("DAXON", "Daxon Technology Inc."),
        ("PHILIP", "Philips"),
        ("MEI", "Panasonic (Matsushita)"),
        ("PAN", "Panasonic (Matsushita)"),
        ("FTI", "Falcon Technologies International"),
        ("INFOMEDI", "Infomedia Inc."),
        ("INFODISC", "Infodisc Technology Co., Ltd."),
        ("PRINCO", "Princo Corp."),
        ("LEADDATA", "Lead Data Inc."),
        ("POSTECH", "Postech Corp."),
        ("AML", "Advanced Media Co., Ltd."),
        ("FUJIFILM", "Fujifilm Corp."),
        ("JVC", "JVC / Victor Company"),
        ("PHILIPS", "Philips"),
    ];

    public static DiscMediaIdInfo? ParseCdAtip(ReadOnlySpan<byte> data)
    {
        if (data.Length < 15)
            return null;

        ushort dataLen = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        if (dataLen < 12)
            return null;

        byte leadInM = data[8];
        byte leadInS = data[9];
        byte leadInF = data[10];
        byte leadOutM = data[12];
        byte leadOutS = data[13];
        byte leadOutF = data[14];

        if (!IsValidMsf(leadInM, leadInS, leadInF) || (leadInM == 0 && leadInS == 0 && leadInF == 0))
            return null;

        string leadInStr = FormatMsf(leadInM, leadInS, leadInF);
        string? leadOutStr = IsValidMsf(leadOutM, leadOutS, leadOutF) && !(leadOutM == 0 && leadOutS == 0 && leadOutF == 0)
            ? FormatMsf(leadOutM, leadOutS, leadOutF)
            : null;

        string? manufacturer = LookupCdAtipManufacturer(leadInM, leadInS, leadInF);
        return new DiscMediaIdInfo(
            Format: "ATIP",
            DiscId: leadInStr,
            Manufacturer: manufacturer,
            StartTimeOfLeadIn: leadInStr,
            LastPossibleStartTimeOfLeadOut: leadOutStr);
    }

    public static DiscMediaIdInfo? ParseDvdPlusAdip(ReadOnlySpan<byte> data)
    {
        // 4-byte READ DISC STRUCTURE header + >= 30 bytes of ADIP Physical Format Information
        if (data.Length < 4 + 30)
            return null;

        ushort dataLen = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        int available = Math.Min(data.Length - 4, Math.Max(0, dataLen - 2));
        if (available < 30)
            return null;

        var adip = data.Slice(4, available);
        string mfrCode = ReadAsciiField(adip.Slice(19, 8));
        string typeCode = ReadAsciiField(adip.Slice(27, 3));
        byte rev = available > 30 ? adip[30] : (byte)0;

        if (string.IsNullOrEmpty(mfrCode) && string.IsNullOrEmpty(typeCode))
            return null;

        string discId = BuildCompositeMid(mfrCode, typeCode, rev, includeRevision: available > 30);
        string? manufacturer = LookupDvdBdManufacturer(mfrCode);
        return new DiscMediaIdInfo(
            Format: "ADIP",
            DiscId: discId,
            Manufacturer: manufacturer);
    }

    public static DiscMediaIdInfo? ParseDvdMinusPrePit(ReadOnlySpan<byte> data)
    {
        // 4-byte READ DISC STRUCTURE header + pre-recorded info fields (Field ID 3 & 4, 8-byte aligned records)
        if (data.Length < 4 + 32)
            return null;

        ushort dataLen = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        int available = Math.Min(data.Length - 4, Math.Max(0, dataLen - 2));
        if (available < 24)
            return null;

        var payload = data.Slice(4, available);
        string part1 = string.Empty;
        string part2 = string.Empty;

        for (int offset = 0; offset + 8 <= payload.Length; offset += 8)
        {
            byte fieldId = payload[offset];
            if (fieldId == 0x03 && string.IsNullOrEmpty(part1))
            {
                part1 = ReadAsciiField(payload.Slice(offset + 1, 6));
            }
            else if (fieldId == 0x04 && string.IsNullOrEmpty(part2))
            {
                part2 = ReadAsciiField(payload.Slice(offset + 1, 6));
            }
        }

        if (string.IsNullOrEmpty(part1) && string.IsNullOrEmpty(part2))
            return null;

        string combined = !string.IsNullOrEmpty(part1) && !string.IsNullOrEmpty(part2)
            ? (part1.Length == 6 && char.IsLetterOrDigit(part1[^1]) && char.IsLetterOrDigit(part2[0]) && !part1.EndsWith(' ')
                ? $"{part1}{part2}"
                : $"{part1} {part2}")
            : (!string.IsNullOrEmpty(part1) ? part1 : part2);

        combined = combined.Trim();
        if (string.IsNullOrEmpty(combined))
            return null;

        string? manufacturer = LookupDvdBdManufacturer(part1.Length > 0 ? part1 : combined);
        return new DiscMediaIdInfo(
            Format: "Pre-pit",
            DiscId: combined,
            Manufacturer: manufacturer);
    }

    public static DiscMediaIdInfo? ParseBdDiscInfo(ReadOnlySpan<byte> data)
    {
        // 4-byte READ DISC STRUCTURE header + 112-byte Blu-ray DI structure ("DI" at offset 0..1, MID at 100..108)
        if (data.Length < 4 + 109)
            return null;

        ushort dataLen = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        int available = Math.Min(data.Length - 4, Math.Max(0, dataLen - 2));
        if (available < 109)
            return null;

        var di = data.Slice(4, available);
        if (di[0] != (byte)'D' || di[1] != (byte)'I')
            return null;

        string mfrCode = ReadAsciiField(di.Slice(100, 6));
        string typeCode = ReadAsciiField(di.Slice(106, 3));
        byte rev = available > 109 ? di[109] : (byte)0xFF;

        if (string.IsNullOrEmpty(mfrCode) && string.IsNullOrEmpty(typeCode))
            return null;

        bool hasRev = available > 109 && rev != 0xFF;
        string discId = BuildCompositeMid(mfrCode, typeCode, rev, includeRevision: hasRev);
        string? manufacturer = LookupDvdBdManufacturer(mfrCode);
        return new DiscMediaIdInfo(
            Format: "DI",
            DiscId: discId,
            Manufacturer: manufacturer);
    }

    public static string? LookupCdAtipManufacturer(byte leadInMin, byte leadInSec, byte leadInFrame)
    {
        // Orange Book ATIP uses specific sub-ranges (exact exception cases first, then Frame/10 plant block)
        if (leadInMin == 97 && leadInSec == 24 && leadInFrame == 1)
            return "Taiyo Yuden Co., Ltd.";
        if (leadInMin == 97 && leadInSec == 24 && leadInFrame == 16)
            return "Sony Corp.";

        byte subBlock = (byte)(leadInFrame / 10);
        foreach (var entry in CdAtipSubBlockTable)
        {
            if (entry.Min == leadInMin && entry.Sec == leadInSec && entry.FrameSubBlock == subBlock)
                return entry.Manufacturer;
        }

        return null;
    }

    public static string? LookupDvdBdManufacturer(string rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
            return null;

        string normalized = rawCode.Trim().ToUpperInvariant();
        foreach (var (prefix, manufacturer) in MidVendorPrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.Ordinal))
                return manufacturer;
        }

        return rawCode.Trim();
    }

    private static string BuildCompositeMid(string mfrCode, string typeCode, byte revision, bool includeRevision)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(mfrCode))
            sb.Append(mfrCode);

        if (!string.IsNullOrEmpty(typeCode))
        {
            if (sb.Length > 0) sb.Append('-');
            sb.Append(typeCode);
        }

        if (includeRevision && sb.Length > 0)
        {
            sb.Append('-');
            sb.Append(revision.ToString("D2"));
        }

        return sb.ToString();
    }

    private static string ReadAsciiField(ReadOnlySpan<byte> span)
    {
        var sb = new StringBuilder(span.Length);
        foreach (byte b in span)
        {
            if (b == 0)
                break;
            if (b >= 0x20 && b <= 0x7E)
                sb.Append((char)b);
        }
        return sb.ToString().Trim();
    }

    private static bool IsValidMsf(byte m, byte s, byte f) => m <= 99 && s <= 59 && f <= 74;

    private static string FormatMsf(byte m, byte s, byte f) => $"{m:D2}m{s:D2}s{f:D2}f";
}
