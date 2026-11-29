using System.Net;
using Juice.Observability.Api.Integrations.Outbound;
using Juice.Observability.Extensibility;
using Juice.Observability.Health.Delivery;

namespace Juice.Observability.Tests.Integrations.Outbound
{
    /// <summary>
    /// <see cref="DestinationPolicy"/> judges an IPv6 address that carries an IPv4 address by the IPv4 address (an AAAA record must not reach metadata or loopback
    /// through NAT64, 6to4, Teredo or an IPv4-compatible form), and the clouds' non-link-local metadata addresses are always refused. Shared with webhooks. No stack.
    /// </summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class AddressClassificationTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static IPAddress Rfc8215(string v4)
        {
            var b = IPAddress.Parse(v4).GetAddressBytes();
            // 64:ff9b:1::/48: the address in bytes 6, 7, 9 and 10, around the reserved byte 8.
            return new IPAddress(new byte[] { 0x00, 0x64, 0xff, 0x9b, 0x00, 0x01, b[0], b[1], 0, b[2], b[3], 0, 0, 0, 0, 0 });
        }

        private static IPAddress Teredo(string clientV4)
        {
            var b = IPAddress.Parse(clientV4).GetAddressBytes();
            return new IPAddress(new byte[] { 0x20, 0x01, 0, 0, 0x41, 0x36, 0xe3, 0x78, 0x80, 0, 0x63, 0xbf, (byte)~b[0], (byte)~b[1], (byte)~b[2], (byte)~b[3] });
        }

        [Theory]
        // NAT64 (RFC 6052): metadata, loopback, link-local, private, reserved, public.
        [InlineData("64:ff9b::a9fe:a9fe", DestinationClass.Blocked)]
        [InlineData("64:ff9b::7f00:1", DestinationClass.Blocked)]
        [InlineData("64:ff9b::169.254.1.1", DestinationClass.Blocked)]
        [InlineData("64:ff9b::240.0.0.1", DestinationClass.Blocked)]
        [InlineData("64:ff9b::10.0.0.1", DestinationClass.Private)]
        [InlineData("64:ff9b::192.168.1.1", DestinationClass.Private)]
        [InlineData("64:ff9b::8.8.8.8", DestinationClass.Public)]
        // 6to4.
        [InlineData("2002:a9fe:a9fe::1", DestinationClass.Blocked)]
        [InlineData("2002:7f00:1::", DestinationClass.Blocked)]
        [InlineData("2002:a00:1::1", DestinationClass.Private)]
        [InlineData("2002:808:808::1", DestinationClass.Public)]
        // IPv4-compatible.
        [InlineData("::169.254.169.254", DestinationClass.Blocked)]
        [InlineData("::127.0.0.1", DestinationClass.Blocked)]
        [InlineData("::10.0.0.1", DestinationClass.Private)]
        [InlineData("::", DestinationClass.Blocked)]
        [InlineData("::1", DestinationClass.Blocked)]
        // Mapped, as before, and inside another prefix.
        [InlineData("::ffff:169.254.169.254", DestinationClass.Blocked)]
        [InlineData("64:ff9b::ffff:7f00:1", DestinationClass.Public)]
        // Not embeddings: documentation, global unicast, unique local.
        [InlineData("2001:db8::1", DestinationClass.Blocked)]
        [InlineData("2606:4700::1111", DestinationClass.Public)]
        [InlineData("fd12::1", DestinationClass.Private)]
        // The clouds' other metadata addresses.
        [InlineData("168.63.129.16", DestinationClass.Blocked)]
        [InlineData("100.100.100.200", DestinationClass.Blocked)]
        [InlineData("::ffff:168.63.129.16", DestinationClass.Blocked)]
        [InlineData("64:ff9b::100.100.100.200", DestinationClass.Blocked)]
        [InlineData("100.100.100.201", DestinationClass.Private)]
        [InlineData("168.63.129.17", DestinationClass.Public)]
        public void Embedded_ipv4_is_classified_as_the_ipv4(string address, DestinationClass expected)
            => Assert.Equal(expected, DestinationPolicy.Classify(IPAddress.Parse(address)));

        [Fact]
        public void Local_use_nat64_and_teredo_are_classified_by_the_embedded_ipv4()
        {
            Assert.Equal(DestinationClass.Blocked, DestinationPolicy.Classify(Rfc8215("169.254.169.254")));
            Assert.Equal(DestinationClass.Blocked, DestinationPolicy.Classify(Rfc8215("127.0.0.1")));
            Assert.Equal(DestinationClass.Private, DestinationPolicy.Classify(Rfc8215("10.1.2.3")));
            Assert.Equal(DestinationClass.Public, DestinationPolicy.Classify(Rfc8215("8.8.8.8")));
            Assert.Equal(DestinationClass.Blocked, DestinationPolicy.Classify(Teredo("169.254.169.254")));
            Assert.Equal(DestinationClass.Blocked, DestinationPolicy.Classify(Teredo("127.0.0.1")));
            Assert.Equal(DestinationClass.Private, DestinationPolicy.Classify(Teredo("10.0.0.1")));
            Assert.Equal(DestinationClass.Public, DestinationPolicy.Classify(Teredo("8.8.8.8")));
        }

        [Fact]
        public void An_aaaa_answer_carrying_metadata_refuses_the_whole_destination()
        {
            // The scenario: a listed public host whose AAAA record is 64:ff9b::a9fe:a9fe (169.254.169.254 through a NAT64 gateway).
            IPAddress[] answer = [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("64:ff9b::a9fe:a9fe")];
            AllowedDestination[] listed = [new("api.example.com", [443])];
            Assert.StartsWith("blocked_address", DestinationPolicy.Check("https", "api.example.com", 443, answer, listed, allowHttpToAllowlisted: true));
            Assert.StartsWith("blocked_address", DestinationPolicy.Check("https", "api.example.com", 443, [IPAddress.Parse("2002:a9fe:a9fe::")], [], allowHttpToAllowlisted: false));
            // A private one inside NAT64 needs an entry like any private address.
            Assert.StartsWith("private_address_not_allowlisted", DestinationPolicy.Check("https", "api.example.com", 443, [IPAddress.Parse("64:ff9b::a00:1")], [], allowHttpToAllowlisted: false));
            Assert.Null(DestinationPolicy.Check("https", "api.example.com", 443, [IPAddress.Parse("64:ff9b::a00:1")], listed, allowHttpToAllowlisted: false));
        }

        [Theory]
        [InlineData("168.63.129.16")]
        [InlineData("100.100.100.200")]
        [InlineData("64:ff9b::a9fe:a9fe")]
        [InlineData("2002:7f00:1::")]
        [InlineData("::a9fe:a9fe")]
        public void The_list_refuses_these_hosts_even_as_internal(string host)
        {
            var (list, errors) = IntegrationDestinations.Validate([new DestinationRequestItem(host, 80, true, true)]);
            Assert.Null(list);
            Assert.Contains("destinations[0].host", errors.Keys);
        }

        // An IPv6 literal that carries an IPv4 address is looked up (listed and requested) as that IPv4 address, so the entry is its canonical form; the
        // connection check, which sees the IPv6 literal, then judges it by the IPv4 address it carries.
        [Theory]
        [InlineData("169.254.169.254", "http://[64:ff9b::a9fe:a9fe]/")]
        [InlineData("169.254.169.254", "http://[2002:a9fe:a9fe::]/")]
        [InlineData("127.0.0.1", "http://[::127.0.0.1]/")]
        [InlineData("168.63.129.16", "http://168.63.129.16/")]
        [InlineData("100.100.100.200", "http://100.100.100.200/")]
        public async Task Client_refuses_them_even_when_a_damaged_row_lists_them(string host, string url)
        {
            using var rig = ClientRig.Create(list: [new IntegrationDestination(host, 80, true, true)]);
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri(url)), Ct));
            Assert.Equal(IntegrationEgressRefusal.BlockedAddress, e.Reason);
        }
    }
}
