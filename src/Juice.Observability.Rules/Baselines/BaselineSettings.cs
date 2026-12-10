using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Juice.Observability.Data;

namespace Juice.Observability.Rules
{
    /// <summary>
    /// The settings of a baseline rule (W-53): <c>"ThresholdSource": { "Provider": "baseline", "Settings": { ... } }</c>. Every property is optional;
    /// the floor's default is the template's (<see cref="DefaultsOf"/>), and MetricThreshold, whose unit is unknown, has none.
    /// </summary>
    internal sealed record BaselineSettings(double Deviations, bool Weekly, double Floor, int History, int MinimumHistory)
    {
        public const string Provider = "baseline";

        /// <summary>A baseline rule observes one value per subject per 5 minutes.</summary>
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

        /// <summary>The template's floor, and its least spread: absolute, and relative to the centre.</summary>
        public sealed record Defaults(double? Floor, double MinimumSpread, double RelativeSpread);

        public static Defaults? DefaultsOf(RuleTemplate template) => template switch
        {
            RuleTemplate.ErrorRate => new(0.01, 0.002, 0.10),
            RuleTemplate.LatencyP95 => new(100, 5, 0.05),
            RuleTemplate.ThroughputAbsent => new(50, 3, 0.10),
            RuleTemplate.HostCpu => new(0.5, 0.02, 0),
            RuleTemplate.HostDisk => new(0.7, 0.01, 0),
            RuleTemplate.MetricThreshold => new(null, 0, 0.05),
            _ => null,
        };

        public static bool Names(RuleDefinition rule) => rule.ThresholdSource?.Provider == Provider;

        /// <summary>The rule's settings, or why they can't be used.</summary>
        public static (BaselineSettings? Settings, IReadOnlyList<string> Errors) Read(RuleDefinition rule)
        {
            var errors = new List<string>();
            if (DefaultsOf(rule.Template) is not { } defaults)
            {
                errors.Add("a baseline rule's template is ErrorRate, LatencyP95, ThroughputAbsent, HostCpu, HostDisk or MetricThreshold");
                return (null, errors);
            }
            if (rule.Window != Window) errors.Add("a baseline rule's Window is 00:05:00");
            double deviations = 3, floor = defaults.Floor ?? double.NaN;
            int history = 14, minimumHistory = 7;
            var weekly = false;
            var given = rule.ThresholdSource?.Settings;
            if (given is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } settings)
            {
                if (settings.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("baseline settings are an object");
                    return (null, errors);
                }
                foreach (var property in settings.EnumerateObject())
                {
                    var value = property.Value;
                    switch (property.Name)
                    {
                        case "deviations" when Number(value) is { } d && d is >= 1 and <= 10:
                            deviations = d;
                            break;
                        case "deviations":
                            errors.Add("deviations is a number from 1 to 10");
                            break;
                        case "floor" when Number(value) is { } f && f >= 0:
                            floor = f;
                            break;
                        case "floor":
                            errors.Add("floor is a finite number, at least 0");
                            break;
                        case "history" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var h) && h is >= 7 and <= 28:
                            history = h;
                            break;
                        case "history":
                            errors.Add("history is a whole number of days from 7 to 28");
                            break;
                        case "minimumHistory" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var m):
                            minimumHistory = m;
                            break;
                        case "minimumHistory":
                            errors.Add("minimumHistory is a whole number of days");
                            break;
                        case "seasonality" when value.ValueKind == JsonValueKind.String && value.GetString() is "none" or "weekly":
                            weekly = value.GetString() == "weekly";
                            break;
                        case "seasonality":
                            errors.Add("seasonality is 'none' or 'weekly'");
                            break;
                        default:
                            errors.Add($"'{(property.Name.Length > 40 ? property.Name[..40] : property.Name)}' is not a baseline setting (deviations, seasonality, floor, history, minimumHistory)");
                            break;
                    }
                }
            }
            if (minimumHistory < 1 || minimumHistory > history) errors.Add("minimumHistory is from 1 day to history");
            if (weekly && history < 14) errors.Add("weekly seasonality needs a history of at least 14 days");
            if (double.IsNaN(floor)) errors.Add("a MetricThreshold baseline rule needs a floor (its unit is unknown)");
            return errors.Count > 0 ? (null, errors) : (new BaselineSettings(deviations, weekly, floor, history, minimumHistory), errors);

            static double? Number(JsonElement value)
                => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
        }

        /// <summary>
        /// What the learned rows rest on: the template and the query it reads with, the scope, the metric, the window and MinimumSamples. A change to any of
        /// them relearns; deviations, floor, seasonality and history don't.
        /// </summary>
        public static string SourceHash(RuleDefinition rule)
        {
            var source = JsonSerializer.Serialize(new
            {
                Template = rule.Template.ToString(), rule.Service, rule.Environment, rule.Host, rule.Metric,
                Window = rule.Window.ToString("c", CultureInfo.InvariantCulture), rule.MinimumSamples,
            });
            // ErrorRate and LatencyP95 stopped counting RabbitMQ.Client's deliver span beside Juice's process span (#383): rows learned before count
            // those messages twice. Other templates' hashes are unchanged, so they keep what they learned.
            if (rule.Template is RuleTemplate.ErrorRate or RuleTemplate.LatencyP95) source += "|messages counted once (#383)";
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        }
    }
}
