using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PlcInspector.Core.Siemens;

public sealed record DbFieldOffset(
    string Path,
    string DataType,
    int ByteOffset,
    int BitOffset,
    int ByteLength,
    string S7Address,
    string Comment);

public sealed record AddressConflict(
    string TagA,
    string TagB,
    string AddressA,
    string AddressB,
    string Description);

public sealed record DbAnalysisReport(
    string BlockName,
    int DbNumber,
    bool IsOptimized,
    int TotalByteLength,
    IReadOnlyList<DbFieldOffset> Fields,
    IReadOnlyList<AddressConflict> Conflicts);

/// <summary>
/// Parses Siemens TIA Portal Non-Optimized SCL Data Block (<c>.db</c>) sources, calculates exact
/// Siemens S7 byte.bit offsets (including bit packing, 2-byte word/struct/array alignment, nested
/// <c>STRUCT</c>, and <c>Array[a..b]</c>), detects SCADA/HMI address overlaps, and exports CSV.
/// </summary>
public static partial class TiaDbAnalyzer
{
    public const string SampleProcessDbSource = """
DATA_BLOCK "DB_PlantProcess"
{ S7_Optimized_Access := 'FALSE' }
VERSION : 1.0
NON_RETAIN
   VAR
      EmergencyStopOk : Bool;   // Safety relay healthy
      AutoModeActive : Bool;   // Plant automatic mode latch
      Conveyor01RunCmd : Bool;   // Conveyor 01 contactor command
      Pump01RunCmd : Bool;   // Feed pump 01 command
      StatusWord : Word;   // Packed line status bits
      TankLevelPct : Real;   // Main tank level (0..100%)
      FlowRateLpm : Real;   // Feed line flow rate (L/min)
      BatchCounter : DInt;   // Completed batch counter
      Motor01 : Struct
         Running : Bool;   // Contactor auxiliary feedback
         Fault : Bool;   // Thermal overload tripped
         SpeedRpm : Int;   // VFD actual speed (RPM)
         CurrentAmp : Real;   // Motor phase current (A)
      END_STRUCT;
      ZoneTemps : Array[0..3] of Real;   // Process zone temperatures (deg C)
      ActiveRecipe : String[16];   // Current product code
   END_VAR

BEGIN
END_DATA_BLOCK
""";

    public static DbAnalysisReport Analyze(string dbSource, int dbNumber = 10)
    {
        var blockName = ExtractBlockName(dbSource);
        bool isOptimized = Regex.IsMatch(dbSource, @"S7_Optimized_Access\s*:=\s*'TRUE'", RegexOptions.IgnoreCase);

        var fields = new List<DbFieldOffset>();
        var scopeStack = new Stack<string>();
        int byteOffset = 0;
        int bitOffset = 0;
        bool inVar = false;

        foreach (var rawLine in dbSource.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("VAR", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("VAR_", StringComparison.OrdinalIgnoreCase))
            {
                inVar = true;
                continue;
            }
            if (line.StartsWith("END_VAR", StringComparison.OrdinalIgnoreCase))
            {
                inVar = false;
                break;
            }
            if (!inVar) continue;

            // Split inline comment
            string comment = string.Empty;
            int commentIdx = line.IndexOf("//", StringComparison.Ordinal);
            if (commentIdx >= 0)
            {
                comment = line[(commentIdx + 2)..].Trim();
                line = line[..commentIdx].Trim();
            }
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("END_STRUCT", StringComparison.OrdinalIgnoreCase))
            {
                if (scopeStack.Count > 0) scopeStack.Pop();
                FlushBitsAndAlignWord(ref byteOffset, ref bitOffset);
                continue;
            }

            // Strip TIA attribute braces like { ExternalAccessible := 'True' }
            line = AttributeBraceRegex().Replace(line, string.Empty).Trim();

            var match = VarDeclRegex().Match(line);
            if (!match.Success) continue;

            string varName = match.Groups["name"].Value.Trim('"');
            string typeSpec = match.Groups["type"].Value.Trim().TrimEnd(';');
            string fullPath = scopeStack.Count == 0
                ? varName
                : string.Join('.', scopeStack.Reverse()) + "." + varName;

            if (typeSpec.Equals("Struct", StringComparison.OrdinalIgnoreCase))
            {
                FlushBitsAndAlignWord(ref byteOffset, ref bitOffset);
                scopeStack.Push(varName);
                continue;
            }

            // Array[lo..hi] of ElemType
            var arrMatch = ArrayTypeRegex().Match(typeSpec);
            if (arrMatch.Success)
            {
                int lo = int.Parse(arrMatch.Groups["lo"].Value, CultureInfo.InvariantCulture);
                int hi = int.Parse(arrMatch.Groups["hi"].Value, CultureInfo.InvariantCulture);
                string elemType = arrMatch.Groups["elem"].Value.Trim();

                FlushBitsAndAlignWord(ref byteOffset, ref bitOffset);
                for (int idx = lo; idx <= hi; idx++)
                {
                    AddPrimitiveField(fields, $"{fullPath}[{idx}]", elemType, dbNumber, ref byteOffset, ref bitOffset, comment);
                }
                FlushBitsAndAlignWord(ref byteOffset, ref bitOffset);
                continue;
            }

            AddPrimitiveField(fields, fullPath, typeSpec, dbNumber, ref byteOffset, ref bitOffset, comment);
        }

        FlushBitsAndAlignWord(ref byteOffset, ref bitOffset);
        var conflicts = DetectFieldOverlaps(fields);

        return new DbAnalysisReport(blockName, dbNumber, isOptimized, byteOffset, fields, conflicts);
    }

    /// <summary>
    /// Validates an external list of S7 absolute addresses (e.g. from an HMI/SCADA tag table)
    /// and reports every byte or bit overlap (such as <c>DB10.DBD0</c> colliding with <c>DB10.DBW2</c>).
    /// </summary>
    public static IReadOnlyList<AddressConflict> DetectExternalTagConflicts(
        IEnumerable<(string TagName, string S7Address)> mappings)
    {
        var parsed = new List<(string Name, string Raw, int Db, int StartBit, int EndBitExclusive)>();
        foreach (var (name, raw) in mappings)
        {
            if (TryParseS7Address(raw, out int db, out int startBit, out int bitLen))
                parsed.Add((name, raw.Trim(), db, startBit, startBit + bitLen));
        }

        var conflicts = new List<AddressConflict>();
        for (int i = 0; i < parsed.Count; i++)
        {
            for (int j = i + 1; j < parsed.Count; j++)
            {
                var a = parsed[i];
                var b = parsed[j];
                if (a.Db != b.Db) continue;
                if (a.StartBit < b.EndBitExclusive && b.StartBit < a.EndBitExclusive)
                {
                    int overlapStartByte = Math.Max(a.StartBit, b.StartBit) / 8;
                    int overlapEndByte = (Math.Min(a.EndBitExclusive, b.EndBitExclusive) - 1) / 8;
                    conflicts.Add(new AddressConflict(
                        a.Name, b.Name, a.Raw, b.Raw,
                        $"Overlap on DB{a.Db} byte(s) {overlapStartByte}..{overlapEndByte}"));
                }
            }
        }

        return conflicts;
    }

    public static string ExportCsv(DbAnalysisReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Path;DataType;ByteOffset;BitOffset;ByteLength;S7Address;Comment");
        foreach (var f in report.Fields)
        {
            var safeComment = f.Comment.Replace(';', ',');
            sb.AppendLine($"{f.Path};{f.DataType};{f.ByteOffset};{f.BitOffset};{f.ByteLength};{f.S7Address};{safeComment}");
        }
        return sb.ToString();
    }

    private static void AddPrimitiveField(
        List<DbFieldOffset> fields,
        string path,
        string typeSpec,
        int dbNumber,
        ref int byteOffset,
        ref int bitOffset,
        string comment)
    {
        string lower = typeSpec.ToLowerInvariant();

        if (lower == "bool")
        {
            fields.Add(new DbFieldOffset(path, "Bool", byteOffset, bitOffset, 1, $"DB{dbNumber}.DBX{byteOffset}.{bitOffset}", comment));
            if (++bitOffset > 7)
            {
                bitOffset = 0;
                byteOffset++;
            }
            return;
        }

        // Flush any open bool bit field before a byte or larger type
        if (bitOffset > 0)
        {
            bitOffset = 0;
            byteOffset++;
        }

        if (lower is "byte" or "char" or "sint" or "usint")
        {
            fields.Add(new DbFieldOffset(path, typeSpec, byteOffset, 0, 1, $"DB{dbNumber}.DBB{byteOffset}", comment));
            byteOffset += 1;
            return;
        }

        // 2-byte boundary alignment for all >= 2-byte types in Siemens Non-Optimized DBs
        if (byteOffset % 2 != 0) byteOffset++;

        var strMatch = StringTypeRegex().Match(typeSpec);
        if (strMatch.Success)
        {
            bool isWString = strMatch.Groups["kind"].Value.Equals("WString", StringComparison.OrdinalIgnoreCase);
            int maxChars = strMatch.Groups["len"].Success
                ? int.Parse(strMatch.Groups["len"].Value, CultureInfo.InvariantCulture)
                : 254;
            int totalBytes = isWString ? 4 + (maxChars * 2) : 2 + maxChars;
            fields.Add(new DbFieldOffset(path, typeSpec, byteOffset, 0, totalBytes, $"DB{dbNumber}.DBB{byteOffset}..{byteOffset + totalBytes - 1}", comment));
            byteOffset += totalBytes;
            if (byteOffset % 2 != 0) byteOffset++;
            return;
        }

        var (byteLen, prefix) = lower switch
        {
            "int" or "uint" or "word" or "s5time" or "date" => (2, "DBW"),
            "dint" or "udint" or "dword" or "real" or "time" or "tod" or "time_of_day" => (4, "DBD"),
            "lreal" or "lint" or "ulint" or "lword" or "ltime" or "date_and_time" or "dt" => (8, "DBB"),
            "dtl" => (12, "DBB"),
            _ => (2, "DBW")
        };

        string s7Addr = byteLen <= 4
            ? $"DB{dbNumber}.{prefix}{byteOffset}"
            : $"DB{dbNumber}.DBB{byteOffset}..{byteOffset + byteLen - 1}";

        fields.Add(new DbFieldOffset(path, typeSpec, byteOffset, 0, byteLen, s7Addr, comment));
        byteOffset += byteLen;
    }

    private static IReadOnlyList<AddressConflict> DetectFieldOverlaps(List<DbFieldOffset> fields)
    {
        var mappings = fields
            .Where(f => !f.S7Address.Contains("..", StringComparison.Ordinal))
            .Select(f => (f.Path, f.S7Address));
        return DetectExternalTagConflicts(mappings);
    }

    private static bool TryParseS7Address(string raw, out int db, out int startBit, out int bitLen)
    {
        db = startBit = bitLen = 0;
        var m = S7AddrRegex().Match(raw.Trim());
        if (!m.Success) return false;

        db = int.Parse(m.Groups["db"].Value, CultureInfo.InvariantCulture);
        string kind = m.Groups["kind"].Value.ToUpperInvariant();
        int byteIdx = int.Parse(m.Groups["byte"].Value, CultureInfo.InvariantCulture);

        if (kind == "DBX")
        {
            if (!m.Groups["bit"].Success) return false;
            int bitIdx = int.Parse(m.Groups["bit"].Value, CultureInfo.InvariantCulture);
            startBit = byteIdx * 8 + bitIdx;
            bitLen = 1;
            return true;
        }

        startBit = byteIdx * 8;
        bitLen = kind switch
        {
            "DBB" => 8,
            "DBW" => 16,
            "DBD" => 32,
            _ => 0
        };
        return bitLen > 0;
    }

    private static void FlushBitsAndAlignWord(ref int byteOffset, ref int bitOffset)
    {
        if (bitOffset > 0)
        {
            bitOffset = 0;
            byteOffset++;
        }
        if (byteOffset % 2 != 0)
            byteOffset++;
    }

    private static string ExtractBlockName(string source)
    {
        var m = BlockNameRegex().Match(source);
        return m.Success ? m.Groups["name"].Value.Trim('"') : "DB_Unnamed";
    }

    [GeneratedRegex(@"DATA_BLOCK\s+""?(?<name>[^""\r\n]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex BlockNameRegex();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex AttributeBraceRegex();

    [GeneratedRegex(@"^(?<name>""[^""]+""|[A-Za-z_][A-Za-z0-9_]*)\s*:\s*(?<type>[^:=;]+)")]
    private static partial Regex VarDeclRegex();

    [GeneratedRegex(@"^Array\s*\[\s*(?<lo>-?\d+)\s*\.\.\s*(?<hi>-?\d+)\s*\]\s*of\s+(?<elem>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ArrayTypeRegex();

    [GeneratedRegex(@"^(?<kind>W?String)(?:\[(?<len>\d+)\])?$", RegexOptions.IgnoreCase)]
    private static partial Regex StringTypeRegex();

    [GeneratedRegex(@"^DB(?<db>\d+)\.(?<kind>DBX|DBB|DBW|DBD)(?<byte>\d+)(?:\.(?<bit>[0-7]))?$", RegexOptions.IgnoreCase)]
    private static partial Regex S7AddrRegex();
}
