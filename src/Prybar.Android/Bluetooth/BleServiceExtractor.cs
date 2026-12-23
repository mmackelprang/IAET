using System.Text.RegularExpressions;
using Prybar.Core.Models;

namespace Prybar.Android.Bluetooth;

/// <summary>
/// Scans decompiled Java source for BLE UUIDs and GATT operations.
/// Searches for:
/// - UUID.fromString("0000180d-0000-1000-8000-00805f9b34fb")
/// - getService(UUID) / getCharacteristic(UUID)
/// - readCharacteristic / writeCharacteristic / setCharacteristicNotification
/// Obfuscation-resistant: matches by Android SDK types, not variable names.
/// </summary>
public static partial class BleServiceExtractor
{
    private static readonly string[] AudioEffectKeywords =
    [
        "AudioEffect",
        "AcousticEchoCanceler",
        "NoiseSuppressor",
        "Visualizer",
        "Equalizer",
        "BassBoost",
        "PresetReverb",
        "LoudnessEnhancer",
    ];

    /// <summary>
    /// Extract BLE service information from a single Java source file.
    /// </summary>
    public static BleExtractionResult Extract(string javaSource, string sourceFile)
    {
        if (string.IsNullOrEmpty(javaSource))
            return BleExtractionResult.Empty;

        var services = new Dictionary<string, BleServiceBuilder>(StringComparer.OrdinalIgnoreCase);
        var characteristics = new Dictionary<string, BleCharacteristicBuilder>(StringComparer.OrdinalIgnoreCase);
        var audioEffectUuids = new List<string>();
        var lines = javaSource.Split('\n');
        var codeLines = StripComments(javaSource).Split('\n');

        var mentionsGatt = Array.Exists(codeLines, l => GattMentionPattern().IsMatch(l));

        // Pass 1: Find all UUIDs
        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];

            foreach (Match match in UuidFromStringPattern().Matches(line))
            {
                var uuid = match.Groups[1].Value;
                if (IsAudioEffectContext(lines, lineIdx))
                {
                    if (!audioEffectUuids.Contains(uuid, StringComparer.OrdinalIgnoreCase))
                        audioEffectUuids.Add(uuid);
                }
                else
                {
                    ClassifyUuid(
                        uuid, sourceFile, line, BleSigLookup.IsStandardUuid(uuid) ? ConfidenceLevel.High : ConfidenceLevel.Medium,
                        services, characteristics);
                }
            }

            // Short UUIDs only count in code: jadx comments are full of offsets such as "B:22:0x0052"
            foreach (Match match in ShortUuidPattern().Matches(codeLines[lineIdx]))
            {
                // Only consider short UUIDs near BLE context
                if (!HasBleContext(codeLines, lineIdx))
                    continue;

                var shortHex = match.Groups[1].Value.ToUpperInvariant();
                var fullUuid = $"0000{shortHex}-0000-1000-8000-00805f9b34fb";
                if (RateShortUuid(fullUuid, Convert.ToInt32(shortHex, 16), codeLines[lineIdx], mentionsGatt) is not { } confidence)
                    continue;

                if (IsAudioEffectContext(lines, lineIdx))
                {
                    if (!audioEffectUuids.Contains(fullUuid, StringComparer.OrdinalIgnoreCase))
                        audioEffectUuids.Add(fullUuid);
                }
                else
                {
                    ClassifyUuid(fullUuid, sourceFile, codeLines[lineIdx], confidence, services, characteristics);
                }
            }
        }

        // Pass 2: Find GATT operations and associate with nearby characteristics
        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];

            if (ReadCharacteristicPattern().IsMatch(line))
                AssociateOperation(BleOperationType.Read, lines, lineIdx, characteristics);

            if (WriteCharacteristicPattern().IsMatch(line))
            {
                // Distinguish Write from WriteNoResponse
                if (WriteNoResponsePattern().IsMatch(line) || HasWriteNoResponseContext(lines, lineIdx))
                    AssociateOperation(BleOperationType.WriteNoResponse, lines, lineIdx, characteristics);
                else
                    AssociateOperation(BleOperationType.Write, lines, lineIdx, characteristics);
            }

            if (SetNotificationPattern().IsMatch(line))
            {
                // setCharacteristicNotification with true = Notify, but we also check for Indicate
                if (IndicatePattern().IsMatch(line) || HasIndicateContext(lines, lineIdx))
                    AssociateOperation(BleOperationType.Indicate, lines, lineIdx, characteristics);
                else
                    AssociateOperation(BleOperationType.Notify, lines, lineIdx, characteristics);
            }
        }

        // Build results
        return BuildResult(services, characteristics, audioEffectUuids);
    }

    /// <summary>
    /// Scan all .java files in a decompiled directory for BLE services.
    /// </summary>
    public static BleExtractionResult ExtractFromDirectory(string decompiledDir)
    {
        ArgumentNullException.ThrowIfNull(decompiledDir);

        if (!Directory.Exists(decompiledDir))
            return BleExtractionResult.Empty;

        var allServices = new Dictionary<string, BleServiceBuilder>(StringComparer.OrdinalIgnoreCase);
        var allCharacteristics = new Dictionary<string, BleCharacteristicBuilder>(StringComparer.OrdinalIgnoreCase);
        var allAudioEffectUuids = new List<string>();

        foreach (var file in Directory.EnumerateFiles(decompiledDir, "*.java", SearchOption.AllDirectories))
        {
#pragma warning disable CA1849 // File scanning loop - ReadAllTextAsync not practical here without extra complexity
            var source = File.ReadAllText(file);
#pragma warning restore CA1849
            var relativePath = Path.GetRelativePath(decompiledDir, file);
            var result = Extract(source, relativePath);

            MergeResults(result, allServices, allCharacteristics, allAudioEffectUuids);
        }

        return BuildResult(allServices, allCharacteristics, allAudioEffectUuids);
    }

    /// <summary>Blanks out Java comments but keeps line breaks, so line numbers stay the same.</summary>
    private static string StripComments(string javaSource) =>
        CommentOrLiteralPattern().Replace(javaSource, m =>
            m.Value.StartsWith("//", StringComparison.Ordinal) ? string.Empty
            : m.Value.StartsWith("/*", StringComparison.Ordinal) ? new string('\n', m.Value.Count(c => c == '\n'))
            : m.Value);

    /// <summary>
    /// Rates a four-digit hex number in BLE code as a UUID. BLE code also has masks, flags and sizes, so a number
    /// that nothing marks as a UUID is kept with low confidence. So is every number in a file that never mentions GATT,
    /// a service or a characteristic. Returns <see langword="null"/> for what cannot be a UUID.
    /// </summary>
    private static ConfidenceLevel? RateShortUuid(string fullUuid, int value, string codeLine, bool mentionsGatt)
    {
        if (value is 0 or 0xFFFF)
            return null; // Never assigned; used as a mask or "none"

        if (!mentionsGatt && value >= 0x100)
            return ConfidenceLevel.Low;

        if (BleSigLookup.LookupService(fullUuid) is not null || BleSigLookup.LookupCharacteristic(fullUuid) is not null)
            return ConfidenceLevel.High;

        // The Bluetooth SIG assigns services, characteristics and member UUIDs from these ranges. Vendors that
        // assign their own mostly pick from the last one too.
        if (value is (>= 0x1800 and <= 0x18FF) or (>= 0x2A00 and <= 0x2CFF) or >= 0xFC00)
            return ConfidenceLevel.Medium;

        var isAboutUuids = codeLine.Contains("uuid", StringComparison.OrdinalIgnoreCase)
            || IsServiceContext(codeLine) || IsCharacteristicContext(codeLine);
        if (value < 0x100)
            return isAboutUuids ? ConfidenceLevel.Low : null; // One byte: a flag, size or offset

        if (value is >= 0x2800 and <= 0x29FF)
            return ConfidenceLevel.Low; // Assigned to declarations and descriptors

        return isAboutUuids ? ConfidenceLevel.Medium : ConfidenceLevel.Low;
    }

    private static void ClassifyUuid(
        string uuid,
        string sourceFile,
        string lineText,
        ConfidenceLevel confidence,
        Dictionary<string, BleServiceBuilder> services,
        Dictionary<string, BleCharacteristicBuilder> characteristics)
    {
        var isService = IsServiceContext(lineText) || BleSigLookup.LookupService(uuid) is not null;
        var isCharacteristic = IsCharacteristicContext(lineText) || BleSigLookup.LookupCharacteristic(uuid) is not null;

        if (isService && !isCharacteristic)
        {
            if (services.TryGetValue(uuid, out var known))
            {
                known.Raise(confidence);
            }
            else
            {
                services[uuid] = new BleServiceBuilder
                {
                    Uuid = uuid,
                    Name = BleSigLookup.LookupService(uuid),
                    IsStandard = BleSigLookup.IsStandardUuid(uuid),
                    SourceFile = sourceFile,
                    Confidence = confidence,
                };
            }
        }
        else
        {
            // Default to characteristic if ambiguous
            if (characteristics.TryGetValue(uuid, out var known))
            {
                known.Raise(confidence);
            }
            else
            {
                characteristics[uuid] = new BleCharacteristicBuilder
                {
                    Uuid = uuid,
                    Name = BleSigLookup.LookupCharacteristic(uuid),
                    SourceFile = sourceFile,
                    Confidence = confidence,
                };
            }
        }
    }

    private static bool IsServiceContext(string line)
    {
        return line.Contains("getService", StringComparison.OrdinalIgnoreCase)
            || line.Contains("SERVICE", StringComparison.Ordinal)
            || line.Contains("BluetoothGattService", StringComparison.Ordinal);
    }

    private static bool IsCharacteristicContext(string line)
    {
        return line.Contains("getCharacteristic", StringComparison.OrdinalIgnoreCase)
            || line.Contains("CHARACTERISTIC", StringComparison.Ordinal)
            || line.Contains("BluetoothGattCharacteristic", StringComparison.Ordinal);
    }

    private static bool IsAudioEffectContext(string[] lines, int lineIdx)
    {
        // Check surrounding lines (within 10 lines) for AudioEffect-related class references
        var start = Math.Max(0, lineIdx - 10);
        var end = Math.Min(lines.Length - 1, lineIdx + 10);

        for (var i = start; i <= end; i++)
        {
            foreach (var keyword in AudioEffectKeywords)
            {
                if (lines[i].Contains(keyword, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static bool HasBleContext(string[] lines, int lineIdx)
    {
        // Check surrounding lines (within 10 lines) for BLE-related references
        var start = Math.Max(0, lineIdx - 10);
        var end = Math.Min(lines.Length - 1, lineIdx + 10);

        for (var i = start; i <= end; i++)
        {
            if (lines[i].Contains("BluetoothGatt", StringComparison.Ordinal)
                || lines[i].Contains("BleManager", StringComparison.OrdinalIgnoreCase)
                || lines[i].Contains("GATT", StringComparison.Ordinal)
                || lines[i].Contains("UUID.fromString", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void AssociateOperation(
        BleOperationType operation,
        string[] lines,
        int lineIdx,
        Dictionary<string, BleCharacteristicBuilder> characteristics)
    {
        // Look for a UUID reference near this operation (within 15 lines before/after)
        var closestUuid = FindNearestUuid(lines, lineIdx, 15);
        if (closestUuid is not null && characteristics.TryGetValue(closestUuid, out var builder))
        {
            if (!builder.Operations.Contains(operation))
                builder.Operations.Add(operation);
        }
        else if (closestUuid is not null)
        {
            // UUID found but not yet tracked as a characteristic - add it
            var newBuilder = new BleCharacteristicBuilder
            {
                Uuid = closestUuid,
                Name = BleSigLookup.LookupCharacteristic(closestUuid),
                Confidence = BleSigLookup.IsStandardUuid(closestUuid) ? ConfidenceLevel.High : ConfidenceLevel.Medium,
            };
            newBuilder.Operations.Add(operation);
            characteristics[closestUuid] = newBuilder;
        }
    }

    private static string? FindNearestUuid(string[] lines, int lineIdx, int radius)
    {
        string? closestUuid = null;
        var closestDistance = int.MaxValue;

        var start = Math.Max(0, lineIdx - radius);
        var end = Math.Min(lines.Length - 1, lineIdx + radius);

        for (var i = start; i <= end; i++)
        {
            foreach (Match match in UuidFromStringPattern().Matches(lines[i]))
            {
                var distance = Math.Abs(i - lineIdx);
                if (distance < closestDistance)
                {
                    closestDistance = distance;
                    closestUuid = match.Groups[1].Value;
                }
            }
        }

        return closestUuid;
    }

    private static bool HasWriteNoResponseContext(string[] lines, int lineIdx)
    {
        var start = Math.Max(0, lineIdx - 5);
        var end = Math.Min(lines.Length - 1, lineIdx + 5);

        for (var i = start; i <= end; i++)
        {
            if (lines[i].Contains("WRITE_TYPE_NO_RESPONSE", StringComparison.Ordinal)
                || lines[i].Contains("writeType", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasIndicateContext(string[] lines, int lineIdx)
    {
        var start = Math.Max(0, lineIdx - 5);
        var end = Math.Min(lines.Length - 1, lineIdx + 5);

        for (var i = start; i <= end; i++)
        {
            if (lines[i].Contains("ENABLE_INDICATION", StringComparison.Ordinal)
                || lines[i].Contains("indicate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static BleExtractionResult BuildResult(
        Dictionary<string, BleServiceBuilder> services,
        Dictionary<string, BleCharacteristicBuilder> characteristics,
        List<string> audioEffectUuids)
    {
        var builtServices = services.Values.Select(s => new BleService
        {
            Uuid = s.Uuid,
            Name = s.Name,
            IsStandardService = s.IsStandard,
            Characteristics = characteristics.Values
                .Where(_ => true) // All characteristics associated with the file
                .Select(c => new BleCharacteristic
                {
                    Uuid = c.Uuid,
                    Name = c.Name,
                    Operations = c.Operations.AsReadOnly(),
                    SourceFile = c.SourceFile,
                    Confidence = c.Confidence,
                })
                .ToList(),
            SourceFile = s.SourceFile,
            Confidence = s.Confidence,
        }).ToList();

        var builtCharacteristics = characteristics.Values.Select(c => new BleCharacteristic
        {
            Uuid = c.Uuid,
            Name = c.Name,
            Operations = c.Operations.AsReadOnly(),
            SourceFile = c.SourceFile,
            Confidence = c.Confidence,
        }).ToList();

        return new BleExtractionResult
        {
            Services = builtServices,
            Characteristics = builtCharacteristics,
            AudioEffectUuids = audioEffectUuids.AsReadOnly(),
        };
    }

    private static void MergeResults(
        BleExtractionResult result,
        Dictionary<string, BleServiceBuilder> allServices,
        Dictionary<string, BleCharacteristicBuilder> allCharacteristics,
        List<string> allAudioEffectUuids)
    {
        foreach (var service in result.Services)
        {
            if (allServices.TryGetValue(service.Uuid, out var known))
            {
                known.Raise(service.Confidence);
            }
            else
            {
                allServices[service.Uuid] = new BleServiceBuilder
                {
                    Uuid = service.Uuid,
                    Name = service.Name,
                    IsStandard = service.IsStandardService,
                    SourceFile = service.SourceFile,
                    Confidence = service.Confidence,
                };
            }
        }

        foreach (var characteristic in result.Characteristics)
        {
            if (allCharacteristics.TryGetValue(characteristic.Uuid, out var existing))
            {
                existing.Raise(characteristic.Confidence);
                foreach (var op in characteristic.Operations)
                {
                    if (!existing.Operations.Contains(op))
                        existing.Operations.Add(op);
                }
            }
            else
            {
                var builder = new BleCharacteristicBuilder
                {
                    Uuid = characteristic.Uuid,
                    Name = characteristic.Name,
                    SourceFile = characteristic.SourceFile,
                    Confidence = characteristic.Confidence,
                };
                foreach (var op in characteristic.Operations)
                    builder.Operations.Add(op);
                allCharacteristics[characteristic.Uuid] = builder;
            }
        }

        foreach (var uuid in result.AudioEffectUuids)
        {
            if (!allAudioEffectUuids.Contains(uuid, StringComparer.OrdinalIgnoreCase))
                allAudioEffectUuids.Add(uuid);
        }
    }

    [GeneratedRegex("""UUID\.fromString\("([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})"\)""", RegexOptions.IgnoreCase)]
    private static partial Regex UuidFromStringPattern();

    // Literals are matched first so that "https://..." is not taken for a comment
    [GeneratedRegex(""""
        "(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'|//[^\n]*|/\*[\s\S]*?(?:\*/|\z)
        """", RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CommentOrLiteralPattern();

    // Exactly four digits, not a mask as in "bits & 0xFFF0", and not the version half of new UUID(... | 0x1000L, ...)
    [GeneratedRegex("""(?<![&^]\s*|\|\s*(?=0x1000))\b0x([0-9a-fA-F]{4})(?![0-9a-fA-F_])(?![lL]?\s*&(?!&))""")]
    private static partial Regex ShortUuidPattern();

    // "service" alone is not enough: every Android app has services of another kind
    [GeneratedRegex("""gatt|characteristic|service_?(?:data_?)?uuid|uuid_?service|\bgetService\(|\b[A-Z0-9_]*SERVICE[A-Z0-9_]*\s*=[^=;]*0x""", RegexOptions.IgnoreCase)]
    private static partial Regex GattMentionPattern();

    [GeneratedRegex("""readCharacteristic""", RegexOptions.IgnoreCase)]
    private static partial Regex ReadCharacteristicPattern();

    [GeneratedRegex("""writeCharacteristic""", RegexOptions.IgnoreCase)]
    private static partial Regex WriteCharacteristicPattern();

    [GeneratedRegex("""setCharacteristicNotification""", RegexOptions.IgnoreCase)]
    private static partial Regex SetNotificationPattern();

    [GeneratedRegex("""WRITE_TYPE_NO_RESPONSE""")]
    private static partial Regex WriteNoResponsePattern();

    [GeneratedRegex("""ENABLE_INDICATION""")]
    private static partial Regex IndicatePattern();

    private abstract class Rated
    {
        public ConfidenceLevel Confidence { get; set; }

        /// <summary>Keeps the best rating of several places in the code.</summary>
        public void Raise(ConfidenceLevel other)
        {
            if (other < Confidence) // High=0 is best
                Confidence = other;
        }
    }

    private sealed class BleServiceBuilder : Rated
    {
        public string Uuid { get; init; } = string.Empty;
        public string? Name { get; init; }
        public bool IsStandard { get; init; }
        public string? SourceFile { get; init; }
    }

    private sealed class BleCharacteristicBuilder : Rated
    {
        public string Uuid { get; init; } = string.Empty;
        public string? Name { get; init; }
        public List<BleOperationType> Operations { get; } = [];
        public string? SourceFile { get; init; }
    }
}

/// <summary>Result of BLE service extraction from decompiled source.</summary>
public sealed record BleExtractionResult
{
    public IReadOnlyList<BleService> Services { get; init; } = [];
    public IReadOnlyList<BleCharacteristic> Characteristics { get; init; } = [];

    /// <summary>
    /// UUIDs identified as Android AudioEffect identifiers (e.g. AcousticEchoCanceler,
    /// NoiseSuppressor) rather than Bluetooth GATT UUIDs. These are excluded from
    /// <see cref="Services"/> and <see cref="Characteristics"/>.
    /// </summary>
    public IReadOnlyList<string> AudioEffectUuids { get; init; } = [];

    internal static BleExtractionResult Empty { get; } = new();
}
