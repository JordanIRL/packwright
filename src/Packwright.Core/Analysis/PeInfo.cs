using System.Reflection.PortableExecutable;
using System.Text;

namespace Packwright.Core.Analysis;

/// <summary>Version resource and header information read from a Windows executable on any OS.</summary>
public sealed class PeInfo
{
    public string Machine { get; private set; } = string.Empty;

    public IReadOnlyList<string> SectionNames { get; private set; } = [];

    public Dictionary<string, string> VersionStrings { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Version? FileVersion { get; private set; }

    public Version? ProductVersion { get; private set; }

    /// <summary>Embedded application manifest, if present.</summary>
    public string Manifest { get; private set; } = string.Empty;

    /// <summary>Offset of data appended after the last section (installer payloads usually live here).</summary>
    public long OverlayOffset { get; private set; }

    public bool IsDotNet { get; private set; }

    public string Get(string key) => VersionStrings.TryGetValue(key, out var v) ? v.Trim() : string.Empty;

    /// <summary>Architecture in PSADT/Intune terms: x86, x64 or arm64.</summary>
    public string Architecture => Machine switch
    {
        "Amd64" => "x64",
        "I386" => "x86",
        "Arm64" => "arm64",
        _ => string.Empty,
    };

    public static PeInfo? TryRead(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return Read(fs);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static PeInfo? Read(Stream stream)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        if (headers.PEHeader is null)
        {
            return null;
        }

        var info = new PeInfo
        {
            Machine = headers.CoffHeader.Machine.ToString(),
            SectionNames = headers.SectionHeaders.Select(s => s.Name).ToList(),
            IsDotNet = headers.CorHeader is not null,
        };

        info.OverlayOffset = headers.SectionHeaders.Length == 0 ? 0 : headers.SectionHeaders.Max(s => (long)s.PointerToRawData + s.SizeOfRawData);

        var resDir = headers.PEHeader.ResourceTableDirectory;
        if (resDir.RelativeVirtualAddress == 0 || resDir.Size == 0)
        {
            return info;
        }

        var section = headers.SectionHeaders.FirstOrDefault(s => resDir.RelativeVirtualAddress >= s.VirtualAddress && resDir.RelativeVirtualAddress < s.VirtualAddress + Math.Max(s.VirtualSize, s.SizeOfRawData));
        if (section.SizeOfRawData <= 0 || section.PointerToRawData < 0
            || (long)section.PointerToRawData + section.SizeOfRawData > stream.Length
            || section.SizeOfRawData > 64 * 1024 * 1024)
        {
            return info;
        }

        var raw = new byte[section.SizeOfRawData];
        stream.Position = section.PointerToRawData;
        stream.ReadExactly(raw);
        var resBase = resDir.RelativeVirtualAddress - section.VirtualAddress;
        if (resBase < 0 || resBase >= raw.Length)
        {
            return info;
        }

        byte[]? ReadData(int dataEntryOffset)
        {
            var p = resBase + (long)dataEntryOffset;
            if (p < 0 || p + 8 > raw.Length)
            {
                return null;
            }

            var rva = BitConverter.ToInt32(raw, (int)p);
            var size = BitConverter.ToInt32(raw, (int)p + 4);
            var fileOffset = rva - (long)section.VirtualAddress;
            if (fileOffset < 0 || size <= 0 || fileOffset + size > raw.Length)
            {
                return null;
            }

            return raw.AsSpan((int)fileOffset, size).ToArray();
        }

        byte[]? FirstLeaf(int dirOffset, int depth)
        {
            var p = resBase + (long)dirOffset;
            if (p < 0 || p + 16 > raw.Length || depth > 3)
            {
                return null;
            }

            var entries = BitConverter.ToUInt16(raw, (int)p + 12) + BitConverter.ToUInt16(raw, (int)p + 14);
            for (var i = 0; i < entries; i++)
            {
                var e = p + 16 + (i * 8L);
                if (e + 8 > raw.Length)
                {
                    return null;
                }

                var target = BitConverter.ToUInt32(raw, (int)e + 4);
                var result = (target & 0x80000000) != 0 ? FirstLeaf((int)(target & 0x7FFFFFFF), depth + 1) : ReadData((int)target);
                if (result is not null)
                {
                    return result;
                }
            }

            return null;
        }

        byte[]? ResourceOfType(int typeId)
        {
            var p = resBase;
            if (p + 16 > raw.Length)
            {
                return null;
            }

            var named = BitConverter.ToUInt16(raw, p + 12);
            var ids = BitConverter.ToUInt16(raw, p + 14);
            for (var i = named; i < named + ids; i++)
            {
                var e = p + 16 + (i * 8);
                if (e + 8 > raw.Length)
                {
                    break;
                }

                var id = BitConverter.ToUInt32(raw, e);
                var target = BitConverter.ToUInt32(raw, e + 4);
                if (id == typeId && (target & 0x80000000) != 0)
                {
                    return FirstLeaf((int)(target & 0x7FFFFFFF), 1);
                }
            }

            return null;
        }

        try
        {
            if (ResourceOfType(16) is { } version)
            {
                info.ParseVersionInfo(version);
            }

            if (ResourceOfType(24) is { } manifest)
            {
                info.Manifest = Encoding.UTF8.GetString(manifest).Trim('\0', '﻿', ' ', '\r', '\n');
            }
        }
        catch (Exception)
        {
            // Damaged resources only mean less metadata.
        }

        return info;
    }

    private void ParseVersionInfo(byte[] data)
    {
        // VS_VERSIONINFO: wLength, wValueLength, wType, "VS_VERSION_INFO", padding, VS_FIXEDFILEINFO, children.
        var (key, valueStart, valueLength, childrenStart, end) = ReadHeader(data, 0, isText: false);
        if (key != "VS_VERSION_INFO")
        {
            return;
        }

        if (valueLength >= 52 && valueStart + 52 <= data.Length && BitConverter.ToUInt32(data, valueStart) == 0xFEEF04BD)
        {
            FileVersion = ToVersion(BitConverter.ToUInt32(data, valueStart + 8), BitConverter.ToUInt32(data, valueStart + 12));
            ProductVersion = ToVersion(BitConverter.ToUInt32(data, valueStart + 16), BitConverter.ToUInt32(data, valueStart + 20));
        }

        var pos = childrenStart;
        while (pos < end)
        {
            var child = ReadHeader(data, pos, isText: false);
            if (child.Key == "StringFileInfo")
            {
                var tablePos = child.ChildrenStart;
                while (tablePos < child.End)
                {
                    var table = ReadHeader(data, tablePos, isText: false);
                    var strPos = table.ChildrenStart;
                    while (strPos < table.End)
                    {
                        var str = ReadHeader(data, strPos, isText: true);
                        if (str.ValueLength > 0 && str.ValueStart < data.Length && !VersionStrings.ContainsKey(str.Key))
                        {
                            var chars = Math.Min(str.ValueLength * 2, data.Length - str.ValueStart);
                            var text = Encoding.Unicode.GetString(data, str.ValueStart, Math.Max(0, chars)).Split('\0')[0];
                            VersionStrings[str.Key] = text;
                        }

                        if (str.End <= strPos)
                        {
                            break;
                        }

                        strPos = Align(str.End);
                    }

                    if (table.End <= tablePos)
                    {
                        break;
                    }

                    tablePos = Align(table.End);
                }
            }

            if (child.End <= pos)
            {
                break;
            }

            pos = Align(child.End);
        }
    }

    private static (string Key, int ValueStart, int ValueLength, int ChildrenStart, int End) ReadHeader(byte[] data, int pos, bool isText)
    {
        if (pos + 6 > data.Length)
        {
            return (string.Empty, pos, 0, data.Length, data.Length);
        }

        var length = BitConverter.ToUInt16(data, pos);
        var valueLength = BitConverter.ToUInt16(data, pos + 2);
        var keyStart = pos + 6;
        var keyEnd = keyStart;
        while (keyEnd + 1 < data.Length && (data[keyEnd] != 0 || data[keyEnd + 1] != 0))
        {
            keyEnd += 2;
        }

        var key = Encoding.Unicode.GetString(data, keyStart, keyEnd - keyStart);
        var valueStart = Align(keyEnd + 2);
        var end = Math.Min(pos + Math.Max((int)length, 6), data.Length);
        var valueBytes = isText ? valueLength * 2 : valueLength;
        var childrenStart = Align(valueStart + valueBytes);
        return (key, valueStart, valueLength, Math.Min(childrenStart, end), end);
    }

    private static int Align(int value) => (value + 3) & ~3;

    private static Version ToVersion(uint ms, uint ls) => new((int)(ms >> 16), (int)(ms & 0xFFFF), (int)(ls >> 16), (int)(ls & 0xFFFF));
}
