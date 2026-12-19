using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Narrator.Core.Hotkey;
using Narrator.Core.TextProcessing;

namespace Narrator.Core.Config;

public static class ConfigLoader
{
    public const int MaxVoiceNameLength = 256;
    public const int MaxLangLength = 64;
    public const int MaxWindowClassNameLength = 256;
    public const int MaxEnvelopeUtf8Bytes = 4096;
    public static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Regex RegionPattern = new("^[A-Za-z0-9-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex LangPattern = new("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$", RegexOptions.CultureInvariant);
    private static readonly Regex PercentagePattern = new(@"^([+-]?)(\d+(?:\.\d+)?)%$", RegexOptions.CultureInvariant);
    private static readonly Regex DecimalPattern = new(@"^\d+(?:\.\d+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex SignedPitchUnitPattern = new(@"^([+-])(\d+(?:\.\d+)?)(Hz|st)$", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, double> NamedRateMultipliers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["default"] = 1.0,
        ["x-slow"] = 0.5,
        ["slow"] = 0.75,
        ["medium"] = 1.0,
        ["fast"] = 1.25,
        ["x-fast"] = 1.5,
    };

    private static readonly HashSet<string> NamedPitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "default",
        "x-low",
        "low",
        "medium",
        "high",
        "x-high",
    };

    public static ConfigLoadResult LoadFromFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return ConfigLoadResult.Failure($"Configuration file not found: '{filePath}'. Copy config.example.json to config.json and configure your Azure Speech credentials.");
        }

        string json;
        try
        {
            json = File.ReadAllText(filePath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ConfigLoadResult.Failure($"Failed to read configuration file '{filePath}': {ex.Message}");
        }

        return LoadFromJson(json);
    }

    public static ConfigLoadResult LoadFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ConfigLoadResult.Failure("Configuration JSON is empty.");
        }

        RawConfig? raw;
        try
        {
            raw = JsonSerializer.Deserialize<RawConfig>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ConfigLoadResult.Failure($"Invalid JSON in configuration: {ex.Message}");
        }

        if (raw is null)
        {
            return ConfigLoadResult.Failure("Configuration JSON deserialized to null.");
        }

        var errors = new List<string>();

        // Azure Speech settings
        string defaultRegion = raw.AzureSpeech?.Region?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(defaultRegion) && !RegionPattern.IsMatch(defaultRegion))
        {
            errors.Add($"azureSpeech.region '{defaultRegion}' must contain only ASCII letters, digits, and hyphens.");
        }

        var validatedResources = new List<AzureSpeechResourceConfig>();
        if (raw.AzureSpeech?.Resources is null || raw.AzureSpeech.Resources.Count == 0)
        {
            errors.Add("azureSpeech.resources must contain at least one resource.");
        }
        else
        {
            for (int i = 0; i < raw.AzureSpeech.Resources.Count; i++)
            {
                RawAzureSpeechResourceConfig? resource = raw.AzureSpeech.Resources[i];
                if (resource is null)
                {
                    errors.Add($"azureSpeech.resources[{i}] must not be null.");
                    continue;
                }

                string resourceName = resource.Name?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(resourceName))
                {
                    errors.Add($"azureSpeech.resources[{i}]: name is required.");
                }

                string resourceLabel = string.IsNullOrWhiteSpace(resourceName)
                    ? $"resource #{i}"
                    : $"'{resourceName}'";

                string resourceKey = resource.Key?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(resourceKey))
                {
                    errors.Add($"azureSpeech.resources[{i}] ({resourceLabel}): key is required.");
                }
                else if (string.Equals(resourceKey, AppConfig.PlaceholderKey, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"azureSpeech.resources[{i}] ({resourceLabel}): key still contains placeholder '{AppConfig.PlaceholderKey}'.");
                }

                string resourceRegion = !string.IsNullOrWhiteSpace(resource.Region)
                    ? resource.Region.Trim()
                    : defaultRegion;

                if (string.IsNullOrWhiteSpace(resourceRegion))
                {
                    errors.Add($"azureSpeech.resources[{i}] ({resourceLabel}): region is required (set resource.region or azureSpeech.region).");
                }
                else if (!RegionPattern.IsMatch(resourceRegion))
                {
                    errors.Add($"azureSpeech.resources[{i}] ({resourceLabel}): region '{resourceRegion}' must contain only ASCII letters, digits, and hyphens.");
                }

                if (!string.IsNullOrWhiteSpace(resourceName)
                    && !string.IsNullOrWhiteSpace(resourceKey)
                    && !string.Equals(resourceKey, AppConfig.PlaceholderKey, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(resourceRegion)
                    && RegionPattern.IsMatch(resourceRegion))
                {
                    validatedResources.Add(new AzureSpeechResourceConfig
                    {
                        Name = resourceName,
                        Key = resourceKey,
                        Region = resourceRegion,
                    });
                }
            }
        }

        string voiceName = string.IsNullOrWhiteSpace(raw.AzureSpeech?.VoiceName)
            ? AppConfig.DefaultVoiceName
            : raw.AzureSpeech!.VoiceName!.Trim();

        ValidateVoiceName(voiceName, errors);

        // Hotkey
        string hotkeyInput = string.IsNullOrWhiteSpace(raw.Hotkey)
            ? AppConfig.DefaultHotkey
            : raw.Hotkey!;

        if (!HotkeyParser.TryParse(hotkeyInput, out HotkeyChord hotkeyChord, out string? hotkeyError))
        {
            errors.Add(hotkeyError ?? "Invalid hotkey.");
        }

        IReadOnlyList<string> hotkeyRehookWindowClasses;
        if (raw.HotkeyRehookWindowClasses.ValueKind == JsonValueKind.Undefined)
        {
            hotkeyRehookWindowClasses = AppConfig.DefaultHotkeyRehookWindowClasses;
        }
        else if (raw.HotkeyRehookWindowClasses.ValueKind != JsonValueKind.Array)
        {
            errors.Add("hotkeyRehookWindowClasses must be an array of window class names (use [] to disable).");
            hotkeyRehookWindowClasses = [];
        }
        else
        {
            JsonElement arrayElement = raw.HotkeyRehookWindowClasses;
            var validatedClasses = new List<string>(arrayElement.GetArrayLength());
            var seenClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int i = 0;
            foreach (JsonElement item in arrayElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    errors.Add($"hotkeyRehookWindowClasses[{i}] must be a non-empty window class name string.");
                    i++;
                    continue;
                }

                string trimmedClassName = item.GetString()?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(trimmedClassName))
                {
                    errors.Add($"hotkeyRehookWindowClasses[{i}] must be a non-empty window class name.");
                    i++;
                    continue;
                }

                if (trimmedClassName.Length > MaxWindowClassNameLength)
                {
                    errors.Add($"hotkeyRehookWindowClasses[{i}] exceeds maximum length of {MaxWindowClassNameLength} characters.");
                    i++;
                    continue;
                }

                if (seenClasses.Add(trimmedClassName))
                {
                    validatedClasses.Add(trimmedClassName);
                }

                i++;
            }

            hotkeyRehookWindowClasses = validatedClasses;
        }

        // SSML settings
        string lang = string.IsNullOrWhiteSpace(raw.Ssml?.Lang)
            ? DeriveLanguageFromVoice(voiceName)
            : raw.Ssml!.Lang!.Trim();

        if (lang.Length > MaxLangLength || !LangPattern.IsMatch(lang))
        {
            errors.Add($"ssml.lang '{lang}' must be a valid BCP-47 language tag (max {MaxLangLength} characters).");
        }

        string rate = string.IsNullOrWhiteSpace(raw.Ssml?.Rate)
            ? AppConfig.DefaultRate
            : raw.Ssml!.Rate!.Trim();

        if (!TryValidateRate(rate, out double effectiveRateMultiplier, out bool isDefaultRate, out string? rateError))
        {
            errors.Add(rateError!);
        }

        string pitch = string.IsNullOrWhiteSpace(raw.Ssml?.Pitch)
            ? AppConfig.DefaultPitch
            : raw.Ssml!.Pitch!.Trim();

        if (!TryValidatePitch(pitch, out bool isDefaultPitch, out string? pitchError))
        {
            errors.Add(pitchError!);
        }

        int cjkLatinBreakMs = raw.Ssml?.CjkLatinBreakMs ?? AppConfig.DefaultCjkLatinBreakMs;
        if (cjkLatinBreakMs < 0 || cjkLatinBreakMs > 2000)
        {
            errors.Add($"ssml.cjkLatinBreakMs must be between 0 and 2000 (got {cjkLatinBreakMs}).");
        }

        int maxUtteranceDurationSeconds = raw.Ssml?.MaxUtteranceDurationSeconds ?? AppConfig.DefaultMaxUtteranceDurationSeconds;
        if (maxUtteranceDurationSeconds <= 0)
        {
            errors.Add($"ssml.maxUtteranceDurationSeconds must be a positive integer (got {maxUtteranceDurationSeconds}).");
        }

        int maxChunkLength = raw.Ssml?.MaxChunkLength ?? AppConfig.DefaultMaxChunkLength;
        if (maxChunkLength < 200 || maxChunkLength > 10000)
        {
            errors.Add($"ssml.maxChunkLength must be between 200 and 10000 (got {maxChunkLength}).");
        }

        // Text processing rule groups
        var compiledRules = new List<CompiledTextRule>();
        if (raw.TextProcessing?.Groups is not null)
        {
            for (int g = 0; g < raw.TextProcessing.Groups.Count; g++)
            {
                RawTextRuleGroup? group = raw.TextProcessing.Groups[g];
                if (group is null)
                {
                    errors.Add($"textProcessing.groups[{g}] must not be null.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(group.Name))
                {
                    errors.Add($"textProcessing.groups[{g}]: name must be a non-empty string.");
                    continue;
                }

                string groupName = group.Name.Trim();
                if (group.Rules is null)
                {
                    errors.Add($"textProcessing.groups[{g}] ('{groupName}'): rules must be an array.");
                    continue;
                }

                bool groupEnabled = group.Enabled ?? true;
                if (!groupEnabled)
                {
                    continue;
                }

                for (int r = 0; r < group.Rules.Count; r++)
                {
                    RawTextRule? rule = group.Rules[r];
                    if (rule is null)
                    {
                        errors.Add($"textProcessing.groups[{g}] ('{groupName}').rules[{r}] must not be null.");
                        continue;
                    }

                    bool ruleEnabled = rule.Enabled ?? true;
                    if (!ruleEnabled)
                    {
                        continue;
                    }

                    string ruleLabel = string.IsNullOrWhiteSpace(rule.Name)
                        ? $"rule #{r}"
                        : $"rule #{r} ('{rule.Name}')";

                    if (string.IsNullOrEmpty(rule.Pattern))
                    {
                        errors.Add($"textProcessing.groups[{g}] ('{groupName}').rules[{r}] ({ruleLabel}): pattern must be a non-empty string.");
                        continue;
                    }

                    bool isRegex = rule.IsRegex ?? false;
                    bool ignoreCase = rule.IgnoreCase ?? false;
                    string replacement = rule.Replacement ?? string.Empty;

                    Regex? compiledRegex = null;
                    if (isRegex)
                    {
                        try
                        {
                            RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
                            if (ignoreCase)
                            {
                                options |= RegexOptions.IgnoreCase;
                            }

                            compiledRegex = new Regex(rule.Pattern, options, RegexMatchTimeout);
                        }
                        catch (ArgumentException ex)
                        {
                            errors.Add($"textProcessing.groups[{g}] ('{groupName}').rules[{r}] ({ruleLabel}): invalid regex pattern: {ex.Message}");
                            continue;
                        }
                    }

                    compiledRules.Add(new CompiledTextRule
                    {
                        GroupName = groupName,
                        Name = string.IsNullOrWhiteSpace(rule.Name) ? $"Rule {r}" : rule.Name!.Trim(),
                        Pattern = rule.Pattern,
                        Replacement = replacement,
                        IsRegex = isRegex,
                        IgnoreCase = ignoreCase,
                        CompiledRegex = compiledRegex,
                    });
                }
            }
        }

        if (errors.Count > 0)
        {
            return ConfigLoadResult.Failure(errors);
        }

        var config = new AppConfig
        {
            AzureSpeech = new AzureSpeechConfig
            {
                Resources = validatedResources,
                VoiceName = voiceName,
            },
            Hotkey = hotkeyChord,
            HotkeyRehookWindowClasses = hotkeyRehookWindowClasses,
            Ssml = new SsmlConfig
            {
                Lang = lang,
                Rate = rate,
                Pitch = pitch,
                EffectiveRateMultiplier = effectiveRateMultiplier,
                IsDefaultRate = isDefaultRate,
                IsDefaultPitch = isDefaultPitch,
                CjkLatinBreakMs = cjkLatinBreakMs,
                MaxUtteranceDurationSeconds = maxUtteranceDurationSeconds,
                MaxChunkLength = maxChunkLength,
            },
            TextRules = compiledRules,
        };

        // Ensure the serialized SSML envelope itself fits comfortably inside the chunk budget.
        SsmlBuildResult emptyEnvelope = SsmlBuilder.BuildWithMetrics(string.Empty, config);
        if (emptyEnvelope.Utf8ByteCount > MaxEnvelopeUtf8Bytes)
        {
            return ConfigLoadResult.Failure(
                $"SSML envelope size ({emptyEnvelope.Utf8ByteCount} bytes) exceeds maximum allowed envelope budget ({MaxEnvelopeUtf8Bytes} bytes).");
        }

        return ConfigLoadResult.Success(config);
    }

    private static void ValidateVoiceName(string voiceName, List<string> errors)
    {
        if (voiceName.Length > MaxVoiceNameLength)
        {
            errors.Add($"azureSpeech.voiceName exceeds maximum length of {MaxVoiceNameLength} characters.");
            return;
        }

        if (voiceName.Any(char.IsWhiteSpace))
        {
            errors.Add("azureSpeech.voiceName must not contain whitespace.");
            return;
        }

        if (UnicodeSanitizer.ContainsInvalidXmlCharacters(voiceName))
        {
            errors.Add("azureSpeech.voiceName contains XML-invalid characters or unpaired surrogates.");
        }
    }

    private static string DeriveLanguageFromVoice(string voiceName)
    {
        string[] parts = voiceName.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            string candidate = $"{parts[0]}-{parts[1]}";
            if (LangPattern.IsMatch(candidate))
            {
                return candidate;
            }
        }

        return AppConfig.DefaultLanguage;
    }

    internal static bool TryValidateRate(
        string rate,
        out double effectiveMultiplier,
        out bool isDefault,
        out string? error)
    {
        effectiveMultiplier = 1.0;
        isDefault = false;
        error = null;

        if (NamedRateMultipliers.TryGetValue(rate, out double namedMultiplier))
        {
            effectiveMultiplier = namedMultiplier;
            isDefault = string.Equals(rate, "default", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        Match pctMatch = PercentagePattern.Match(rate);
        if (pctMatch.Success)
        {
            // Azure SSML treats percentages as relative adjustments with '+' optional:
            // "-50%" => 0.5x, "0%" => 1.0x, "50%"/"+50%" => 1.5x, "100%"/"+100%" => 2.0x.
            string sign = pctMatch.Groups[1].Value;
            if (!double.TryParse(pctMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double magnitude))
            {
                error = $"ssml.rate '{rate}' is not a valid percentage.";
                return false;
            }

            double deltaPercent = sign == "-" ? -magnitude : magnitude;
            if (deltaPercent < -50.0 || deltaPercent > 100.0)
            {
                error = $"ssml.rate percentage '{rate}' must be between -50% and +100% (Azure Speech supported range).";
                return false;
            }

            effectiveMultiplier = 1.0 + (deltaPercent / 100.0);
            isDefault = Math.Abs(deltaPercent) < 1e-9;
            return true;
        }

        if (DecimalPattern.IsMatch(rate))
        {
            if (!double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out double multiplier))
            {
                error = $"ssml.rate '{rate}' is not a valid decimal multiplier.";
                return false;
            }

            if (multiplier < 0.5 || multiplier > 2.0)
            {
                error = $"ssml.rate multiplier '{rate}' must be between 0.5 and 2.0 (Azure Speech supported range).";
                return false;
            }

            effectiveMultiplier = multiplier;
            isDefault = Math.Abs(multiplier - 1.0) < 1e-9;
            return true;
        }

        error = $"ssml.rate '{rate}' is invalid. Use a named rate, a relative percentage (-50% to +100%), or a multiplier (0.5 to 2.0).";
        return false;
    }

    internal static bool TryValidatePitch(string pitch, out bool isDefault, out string? error)
    {
        isDefault = false;
        error = null;

        if (NamedPitches.Contains(pitch))
        {
            isDefault = string.Equals(pitch, "default", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        Match pctMatch = PercentagePattern.Match(pitch);
        if (pctMatch.Success)
        {
            string sign = pctMatch.Groups[1].Value;
            if (!double.TryParse(pctMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double magnitude))
            {
                error = $"ssml.pitch '{pitch}' is not a valid percentage.";
                return false;
            }

            double deltaPercent = sign == "-" ? -magnitude : magnitude;
            if (deltaPercent < -50.0 || deltaPercent > 50.0)
            {
                error = $"ssml.pitch percentage '{pitch}' must be between -50% and +50%.";
                return false;
            }

            isDefault = Math.Abs(deltaPercent) < 1e-9;
            return true;
        }

        Match unitMatch = SignedPitchUnitPattern.Match(pitch);
        if (unitMatch.Success)
        {
            if (!double.TryParse(unitMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double magnitude))
            {
                error = $"ssml.pitch '{pitch}' is not a valid pitch offset.";
                return false;
            }

            isDefault = Math.Abs(magnitude) < 1e-9;
            return true;
        }

        error = $"ssml.pitch '{pitch}' is invalid. Use a named pitch, a relative percentage (-50% to +50%), or a signed Hz/st offset.";
        return false;
    }

    private sealed class RawConfig
    {
        public RawAzureSpeechConfig? AzureSpeech { get; set; }
        public string? Hotkey { get; set; }
        public JsonElement HotkeyRehookWindowClasses { get; set; }
        public RawSsmlConfig? Ssml { get; set; }
        public RawTextProcessingConfig? TextProcessing { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class RawAzureSpeechConfig
    {
        public string? Region { get; set; }
        public string? VoiceName { get; set; }
        public List<RawAzureSpeechResourceConfig?>? Resources { get; set; }
    }

    private sealed class RawAzureSpeechResourceConfig
    {
        public string? Name { get; set; }
        public string? Key { get; set; }
        public string? Region { get; set; }
    }

    private sealed class RawSsmlConfig
    {
        public string? Lang { get; set; }
        public string? Rate { get; set; }
        public string? Pitch { get; set; }
        public int? CjkLatinBreakMs { get; set; }
        public int? MaxUtteranceDurationSeconds { get; set; }
        public int? MaxChunkLength { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class RawTextProcessingConfig
    {
        public List<RawTextRuleGroup?>? Groups { get; set; }
    }

    private sealed class RawTextRuleGroup
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public bool? Enabled { get; set; }
        public List<RawTextRule?>? Rules { get; set; }
    }

    private sealed class RawTextRule
    {
        public string? Name { get; set; }
        public string? Pattern { get; set; }
        public string? Replacement { get; set; }
        public bool? IsRegex { get; set; }
        public bool? IgnoreCase { get; set; }
        public bool? Enabled { get; set; }
    }
}
