using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Rum.Contracts;

namespace Juice.Observability.Tests.Rum
{
    /// <summary>The shared RUM contract (RUM-0 A): origin canonicalisation against the vectors the SDK runs too, the app key format, the snapshot. No database.</summary>
    [Trait("Milestone", "RUM-0")]
    public sealed class RumContractsTests
    {
        private static string VectorsPath(string file, [System.Runtime.CompilerServices.CallerFilePath] string here = "")
            => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "src", "Juice.Observability.Rum.Contracts", "Vectors", file));

        [Fact]
        public void RumOrigin_vectors()
        {
            var vectors = JsonNode.Parse(File.ReadAllText(VectorsPath("origins.json")))!.AsArray();
            Assert.True(vectors.Count > 30);
            var wrong = new List<string>();
            foreach (var vector in vectors)
            {
                var input = (string)vector!["input"]!;
                var expected = (string?)vector["expected"];
                var ok = RumOrigin.TryNormalize(input, out var origin);
                if (ok != expected is not null || origin != expected)
                {
                    wrong.Add($"{JsonSerializer.Serialize(input)}: expected {expected ?? "refused"}, got {(ok ? origin : "refused")}");
                }
            }
            Assert.Empty(wrong);
        }

        [Fact]
        public void RumOrigin_canonical_form_is_a_fixed_point()
        {
            Assert.False(RumOrigin.TryNormalize(null, out _));
            foreach (var vector in JsonNode.Parse(File.ReadAllText(VectorsPath("origins.json")))!.AsArray().Select(v => (string?)v!["expected"]).OfType<string>())
            {
                Assert.True(RumOrigin.TryNormalize(vector, out var again));
                Assert.Equal(vector, again);
            }
        }

        [Fact]
        public void RumRoute_vectors()
        {
            var vectors = JsonNode.Parse(File.ReadAllText(VectorsPath("routes.json")))!.AsArray();
            var wrong = vectors.Select(v => ((string)v!["input"]!, (string)v["expected"]!))
                .Where(v => RumRoute.Normalize(v.Item1) != v.Item2)
                .Select(v => $"{JsonSerializer.Serialize(v.Item1)}: expected {v.Item2}, got {RumRoute.Normalize(v.Item1)}").ToList();
            Assert.Empty(wrong);
            Assert.All(vectors, v => Assert.Equal((string)v!["expected"]!, RumRoute.Normalize((string)v["expected"]!)));
        }

        [Fact]
        public void RumSession_id_format()
        {
            Assert.Matches(RumSession.Id(), "0123456789abcdef0123456789abcdef");
            Assert.DoesNotMatch(RumSession.Id(), "0123456789ABCDEF0123456789abcdef");
            Assert.DoesNotMatch(RumSession.Id(), "0123456789abcdef0123456789abcdef\n");
        }

        [Fact]
        public void RumAppKey_format()
        {
            var hex = "0123456789abcdef0123456789abcdef";
            Assert.Matches(RumAppKey.Format(), "jrk_" + hex);
            Assert.DoesNotMatch(RumAppKey.Format(), "jrk_" + hex[..31]);
            Assert.DoesNotMatch(RumAppKey.Format(), "jrk_" + hex + "0");
            Assert.DoesNotMatch(RumAppKey.Format(), "jrk_" + hex.ToUpperInvariant());
            Assert.DoesNotMatch(RumAppKey.Format(), "jrk_" + hex[..31] + "g");
            Assert.DoesNotMatch(RumAppKey.Format(), "JRK_" + hex);
            Assert.DoesNotMatch(RumAppKey.Format(), "jot_" + hex);
            Assert.DoesNotMatch(RumAppKey.Format(), "jrk_" + hex + "\n");
            Assert.DoesNotMatch(RumAppKey.Format(), " jrk_" + hex);
            Assert.DoesNotMatch(RumAppKey.Format(), "");
        }

        [Fact]
        public void RumSnapshot_round_trips_and_ignores_unknown_fields()
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var snapshot = new RumSnapshot(1, new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero), [
                new RumSnapshotRegistration(Guid.CreateVersion7(), "shop", "web", "production", "public", ["jrk_0123456789abcdef0123456789abcdef"],
                    ["https://shop.example.com"], ["q"], 0.25, 30, 50, 600, ["/cart/:id"]),
            ]);
            var json = JsonSerializer.Serialize(snapshot, options);
            var back = JsonSerializer.Deserialize<RumSnapshot>(json, options)!;
            Assert.Equal(JsonSerializer.Serialize(back, options), json);

            // A newer writer's fields are ignored by an older reader.
            var newer = JsonNode.Parse(json)!.AsObject();
            newer["future"] = "x";
            newer["registrations"]![0]!.AsObject()["futureField"] = new JsonArray(1, 2);
            var read = JsonSerializer.Deserialize<RumSnapshot>(newer.ToJsonString(), options)!;
            Assert.Equal(json, JsonSerializer.Serialize(read, options));
        }
    }
}
