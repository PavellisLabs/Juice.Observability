using System.Net;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Outbound;
using Juice.Observability.Extensibility;
using Juice.Observability.Health.Delivery;

namespace Juice.Observability.Tests.Integrations.Outbound
{
    /// <summary>The destination list and the client's refusals that need no server (W-27, AC-46). No database, no network: every refusal here comes before a connection.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class OutboundUnitTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static DestinationRequestItem Item(string? host, int? port = null, bool? isInternal = null, bool? allowHttp = null) => new(host, port, isInternal, allowHttp);

        private static Dictionary<string, List<string>> Errors(params DestinationRequestItem[] items) => IntegrationDestinations.Validate(items).Errors;

        [Fact]
        public void Destination_entry_validation()
        {
            // The default port is 443; names are lowercase punycode without a trailing dot; IP literals are canonical, IPv4-mapped ones as the IPv4 they carry.
            var (list, errors) = IntegrationDestinations.Validate([Item("Api.Example.COM."), Item("Bücher.example", 8443, true), Item("::ffff:10.1.2.3", 80, true, true), Item("[2606:4700::1111]")]);
            Assert.Empty(errors);
            Assert.Equal(["api.example.com:443", "xn--bcher-kva.example:8443", "10.1.2.3:80", "[2606:4700::1111]:443"], list!.Select(d => d.Key));
            Assert.True(list![2].AllowHttp);

            // Each refused entry names its field.
            Assert.Contains("destinations[0].host", Errors(Item("*.example.com")).Keys);
            Assert.Contains("destinations[0].host", Errors(Item("10.0.0.0/8")).Keys);
            Assert.Contains("destinations[0].host", Errors(Item("https://api.example.com/x")).Keys);
            Assert.Contains("destinations[0].host", Errors(Item("user@api.example.com")).Keys);
            Assert.Contains("destinations[0].host", Errors(Item("api.example.com:443")).Keys);
            Assert.Contains("destinations[0].host", Errors(Item("")).Keys);
            Assert.Contains("destinations[0].host", Errors(Item(null)).Keys);
            foreach (var blocked in new[] { "127.0.0.1", "127.1", "2130706433", "0.0.0.0", "169.254.169.254", "[::1]", "fe80::1", "localhost", "a.localhost", "::ffff:127.0.0.1", "224.0.0.1", "255.255.255.255" })
            {
                Assert.Contains("destinations[0].host", Errors(Item(blocked)).Keys);
                // Even an internal entry can't list them.
                Assert.Contains("destinations[0].host", Errors(Item(blocked, 80, true, true)).Keys);
            }
            Assert.Contains("destinations[0].allowHttp", Errors(Item("api.example.com", 80, false, true)).Keys);
            Assert.Contains("destinations[1].port", Errors(Item("a.example.com"), Item("b.example.com", 0)).Keys);
            Assert.Contains("destinations[0].port", Errors(Item("a.example.com", 70000)).Keys);
            Assert.Contains("destinations[1].host", Errors(Item("a.example.com"), Item("A.example.com", 443)).Keys);
            Assert.Contains("destinations", Errors([.. Enumerable.Range(0, 21).Select(i => Item($"h{i}.example.com"))]).Keys);
            Assert.Empty(Errors([.. Enumerable.Range(0, 20).Select(i => Item($"h{i}.example.com"))]));
            Assert.Contains("destinations", IntegrationDestinations.Validate(null).Errors.Keys);
            // The same host on another port is another entry.
            Assert.Empty(Errors(Item("a.example.com"), Item("a.example.com", 8443)));
        }

        [Fact]
        public void Stored_list_round_trips_and_a_damaged_one_reads_as_empty()
        {
            var list = IntegrationDestinations.Validate([Item("a.example.com"), Item("10.1.2.3", 8080, true, true)]).Value!;
            Assert.Equal(list, IntegrationDestinations.Parse(IntegrationDestinations.Serialize(list)));
            Assert.Empty(IntegrationDestinations.Parse("[]"));
            Assert.Empty(IntegrationDestinations.Parse(null));
            Assert.Empty(IntegrationDestinations.Parse("{not json"));
        }

        [Fact]
        public void Ip_literal_and_ipv4_mapped_classified()
        {
            Assert.Equal("10.0.0.5", IntegrationHttpClient.CanonicalHost(new Uri("http://[::ffff:10.0.0.5]/")));
            Assert.Equal("10.0.0.5", IntegrationHttpClient.CanonicalHost(new Uri("http://10.0.0.5/")));
            Assert.Equal("127.0.0.1", IntegrationHttpClient.CanonicalHost(new Uri("http://127.1/")));
            Assert.Equal("api.example.com", IntegrationHttpClient.CanonicalHost(new Uri("https://API.example.com./")));
            Assert.Equal("2606:4700::1111", IntegrationHttpClient.CanonicalHost(new Uri("https://[2606:4700::1111]/")));
            Assert.Equal(DestinationClass.Blocked, DestinationPolicy.Classify(IPAddress.Parse("::ffff:127.0.0.1")));
            Assert.Equal(DestinationClass.Blocked, DestinationPolicy.Classify(IPAddress.Parse("::ffff:169.254.169.254")));
            Assert.Equal(DestinationClass.Private, DestinationPolicy.Classify(IPAddress.Parse("::ffff:10.1.1.1")));
            Assert.Equal(DestinationClass.Private, DestinationPolicy.Classify(IPAddress.Parse("fd12::1")));
            Assert.Equal(DestinationClass.Public, DestinationPolicy.Classify(IPAddress.Parse("2606:4700::1111")));
        }

        [Fact]
        public void Dns_answer_mixing_public_and_private_refused()
        {
            // The client resolves once, in SafeHttpClient's connect callback, and passes every address to this check.
            IPAddress[] mixed = [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.7")];
            Assert.StartsWith("private_address_not_allowlisted", DestinationPolicy.Check("https", "api.example.com", 443, mixed, [], allowHttpToAllowlisted: true));
            // An internal entry makes private fine, but one blocked address in the answer still refuses all of it.
            AllowedDestination[] listed = [new("api.example.com", [443])];
            Assert.Null(DestinationPolicy.Check("https", "api.example.com", 443, mixed, listed, allowHttpToAllowlisted: true));
            IPAddress[] withLoopback = [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("127.0.0.1")];
            Assert.StartsWith("blocked_address", DestinationPolicy.Check("https", "api.example.com", 443, withLoopback, listed, allowHttpToAllowlisted: true));
        }

        [Fact]
        public async Task Unlisted_public_host_refused_counted_unlisted()
        {
            using var rig = ClientRig.Create();
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://example.org/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.NotListed, e.Reason);
            Assert.Equal(("unlisted", "refused_notlisted"), Assert.Single(rig.Metrics.Seen(rig.Instance)));
            // The refused host is in the Warning, not in the metric; and a listed host on another port, or its sub-domain, is not listed.
            Assert.Contains(rig.Logs.At(Microsoft.Extensions.Logging.LogLevel.Warning), l => l.Message.Contains("example.org:443"));
            using var other = ClientRig.Create(list: [new("api.example.com", 443, false, false)]);
            foreach (var url in new[] { "https://api.example.com:8443/", "https://x.api.example.com/", "https://example.com/", "https://127.0.0.1/", "ftp://api.example.com/" })
            {
                await Assert.ThrowsAsync<IntegrationEgressException>(() => other.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri(url)), Ct));
            }
            // Every refusal counted under "unlisted" (a different host never makes a new label), the ftp one as a scheme refusal.
            Assert.All(other.Metrics.Seen(other.Instance), s => Assert.Equal("unlisted", s.Destination));
            Assert.Equal(5, other.Metrics.Seen(other.Instance).Count);
            // A relative URI is a bug in the plugin, not an egress attempt.
            await Assert.ThrowsAsync<ArgumentException>(() => other.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("/x", UriKind.Relative)), Ct));
        }

        [Fact]
        public async Task User_info_and_http_without_allow_http_refused()
        {
            using var rig = ClientRig.Create(list: [new("api.example.com", 443, false, false), new("api.example.com", 80, true, false)]);
            var userInfo = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://user:pw@api.example.com/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.SchemeRefused, userInfo.Reason);
            Assert.DoesNotContain("pw", userInfo.ToString());
            // Plain http needs AllowHttp on the entry, which needs Internal; an internal entry without it is refused too.
            var http = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("http://api.example.com/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.SchemeRefused, http.Reason);
        }

        [Fact]
        public async Task Loopback_link_local_metadata_refused_even_if_listed()
        {
            // The list can't hold these (the API refuses them); a damaged or hand-edited row still can, and the connection check refuses them all the same. An IPv6 literal that carries an IPv4 address (::1) is looked up as that address (0.0.0.1).
            using var rig = ClientRig.Create(list:
            [
                new("127.0.0.1", 80, true, true), new("169.254.169.254", 80, true, true), new("0.0.0.1", 80, true, true), new("localhost", 80, true, true), new("0.0.0.0", 80, true, true),
            ]);
            foreach (var url in new[] { "http://127.0.0.1/", "http://169.254.169.254/latest/meta-data/", "http://[::1]/", "http://localhost/", "http://0.0.0.0/" })
            {
                var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri(url)), Ct));
                Assert.Equal(IntegrationEgressRefusal.BlockedAddress, e.Reason);
            }
            Assert.All(rig.Metrics.Seen(rig.Instance), s => Assert.Equal("refused_blockedaddress", s.Result));
            Assert.Equal(["0.0.0.0:80", "0.0.0.1:80", "127.0.0.1:80", "169.254.169.254:80", "localhost:80"], rig.Metrics.Seen(rig.Instance).Select(s => s.Destination).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task Ipv4_mapped_loopback_is_judged_as_the_ipv4()
        {
            using var rig = ClientRig.Create(list: [new("127.0.0.1", 80, true, true), new("10.255.255.1", 80, false, false)]);
            var loopback = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("http://[::ffff:127.0.0.1]/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.BlockedAddress, loopback.Reason);
        }

        [Fact]
        public async Task Private_address_refused_unless_internal()
        {
            using var rig = ClientRig.Create(list: [new("10.255.255.1", 443, false, false), new("192.168.254.254", 443, false, false)]);
            foreach (var url in new[] { "https://10.255.255.1/", "https://192.168.254.254/", "https://[::ffff:10.255.255.1]/" })
            {
                var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri(url)), Ct));
                Assert.Equal(IntegrationEgressRefusal.PrivateNotInternal, e.Reason);
            }
            Assert.All(rig.Metrics.Seen(rig.Instance), s => Assert.Equal("refused_privatenotinternal", s.Result));
        }

        [Theory]
        [InlineData("Authorization")]
        [InlineData("authorization")]
        [InlineData("Cookie")]
        [InlineData("Host")]
        [InlineData("Proxy-Authorization")]
        [InlineData("Proxy-Whatever")]
        [InlineData("Connection")]
        [InlineData("Transfer-Encoding")]
        [InlineData("Upgrade")]
        [InlineData("Content-Length")]
        [InlineData("X-Bad\r\nInjected")]
        [InlineData("")]
        public async Task Plugin_authorization_cookie_host_headers_refused(string name)
        {
            using var rig = ClientRig.Create(list: [new("api.example.com", 443, false, false)]);
            var request = new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")) { Headers = new Dictionary<string, string> { [name] = "x" } };
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(request, Ct));
            Assert.Equal(IntegrationEgressRefusal.HeaderRefused, e.Reason);
            Assert.Equal(("api.example.com:443", "refused_headerrefused"), Assert.Single(rig.Metrics.Seen(rig.Instance)));
        }

        [Fact]
        public async Task Header_value_with_line_break_refused()
        {
            using var rig = ClientRig.Create(list: [new("api.example.com", 443, false, false)]);
            var request = new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")) { Headers = new Dictionary<string, string> { ["X-Ok"] = "a\r\nCookie: b" } };
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(request, Ct));
            Assert.Equal(IntegrationEgressRefusal.HeaderRefused, e.Reason);
        }

        [Fact]
        public async Task Credential_secret_not_declared_refused()
        {
            using var rig = ClientRig.Create(list: [new("api.example.com", 443, false, false)], declared: ["token"], secrets: new Dictionary<string, string> { ["token"] = "t0", ["other"] = "canary-not-declared" });
            foreach (var credential in new IntegrationCredential[]
            {
                new IntegrationCredential.Bearer("other"), new IntegrationCredential.Basic("other", "token"), new IntegrationCredential.Header("X-Key", "other"),
            })
            {
                var e = await Assert.ThrowsAsync<IntegrationSecretException>(() => rig.Client.SendAsync(
                    new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")) { Credential = credential }, Ct));
                Assert.DoesNotContain("canary-not-declared", e.ToString());
            }
            Assert.Empty(rig.SecretsAsked);
            // A credential header can't be one of the refused ones either (Authorization is what a Bearer or Basic becomes).
            var cookie = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(
                new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")) { Credential = new IntegrationCredential.Header("Cookie", "token") }, Ct));
            Assert.Equal(IntegrationEgressRefusal.HeaderRefused, cookie.Reason);
        }

        [Fact]
        public async Task Secret_is_not_read_for_a_call_that_is_refused()
        {
            using var rig = ClientRig.Create(list: [new("api.example.com", 443, false, false)], declared: ["token"], secrets: new Dictionary<string, string> { ["token"] = "t0" });
            await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(
                new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://unlisted.example.com/")) { Credential = new IntegrationCredential.Bearer("token") }, Ct));
            Assert.Empty(rig.SecretsAsked);
        }

        [Fact]
        public async Task Request_body_over_cap_refused_before_any_connection()
        {
            using var rig = ClientRig.Create(list: [new("api.example.com", 443, false, false)], configure: o => o.MaxRequestBytes = 100);
            // Known length, and unknown length (a stream): both refused.
            var known = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(
                new IntegrationHttpRequest(HttpMethod.Post, new Uri("https://api.example.com/")) { Content = new ByteArrayContent(new byte[101]) }, Ct));
            Assert.Equal(IntegrationEgressRefusal.RequestTooLarge, known.Reason);
            var streamed = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(
                new IntegrationHttpRequest(HttpMethod.Post, new Uri("https://api.example.com/")) { Content = new PushContent(1000) }, Ct));
            Assert.Equal(IntegrationEgressRefusal.RequestTooLarge, streamed.Reason);
        }

        private sealed class PushContent(int length) : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => stream.WriteAsync(new byte[length]).AsTask();

            protected override bool TryComputeLength(out long length1)
            {
                length1 = 0;
                return false;
            }
        }

        [Fact]
        public async Task Closed_client_refuses_every_call()
        {
            var rig = ClientRig.Create(list: [new("api.example.com", 443, false, false)]);
            await rig.Client.DisposeAsync();
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.Closed, e.Reason);
            Assert.Equal("refused_closed", Assert.Single(rig.Metrics.Seen(rig.Instance)).Result);
            rig.Dispose();
        }

        [Fact]
        public void Refusal_metric_names_are_the_lowercase_reason()
        {
            Assert.Equal("refused_notlisted", IntegrationHttpMetrics.Refused(IntegrationEgressRefusal.NotListed));
            Assert.Equal("refused_privatenotinternal", IntegrationHttpMetrics.Refused(IntegrationEgressRefusal.PrivateNotInternal));
            Assert.Equal("refused_responsetoolarge", IntegrationHttpMetrics.Refused(IntegrationEgressRefusal.ResponseTooLarge));
            Assert.Equal("refused_closed", IntegrationHttpMetrics.Refused(IntegrationEgressRefusal.Closed));
        }
    }
}
