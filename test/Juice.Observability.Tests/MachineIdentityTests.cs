using System.Security.Claims;
using Juice.Notifications.Hosting;
using Juice.Notifications.Inbox;
using Juice.Observability.Api;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Discovery;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// H2 (W-37): which tokens are programs, not people, by provider. A program is never an inbox subscriber (so never listed or assigned), and never
    /// an incident's own assignee. A user's token of the same provider is a person, whatever client claims it carries.
    /// </summary>
    public class MachineIdentityTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly (string, string) Tenant = ("platform_tenant", LocalStack.TenantKey);

        private static ClaimsPrincipal Token(params (string Type, string Value)[] claims)
            => new(new ClaimsIdentity(claims.Append(Tenant).Append(("roles", "admin")).Select(c => new Claim(c.Item1, c.Item2)), "test", "preferred_username", "roles"));

        public static TheoryData<string, ClaimsPrincipal> Machines => new()
        {
            { "keycloak service account", Token(("sub", "sa-1"), ("client_id", "ops-bot"), ("azp", "ops-bot"), ("preferred_username", "service-account-ops-bot")) },
            { "entra app-only v2 (idtyp)", Token(("sub", "oid-1"), ("oid", "oid-1"), ("tid", "t-1"), ("azp", "app-1"), ("idtyp", "app")) },
            { "entra app-only v2 (no idtyp, no scp)", Token(("sub", "oid-1"), ("oid", "oid-1"), ("tid", "t-1"), ("azp", "app-1"), ("azpacr", "1")) },
            { "entra app-only v1 (appid)", Token(("sub", "oid-1"), ("oid", "oid-1"), ("tid", "t-1"), ("appid", "app-1"), ("appidacr", "1")) },
            { "okta client credentials", Token(("sub", "0oaClient"), ("cid", "0oaClient"), ("scp", "juice")) },
            { "auth0 machine to machine", Token(("sub", "abc@clients"), ("azp", "abc"), ("gty", "client-credentials")) },
        };

        public static TheoryData<string, ClaimsPrincipal> Users => new()
        {
            { "keycloak user", Token(("sub", "u-1"), ("azp", "juice-console"), ("preferred_username", "erin")) },
            { "keycloak user, other client_id", Token(("sub", "u-1"), ("client_id", "a"), ("azp", "b")) },
            { "entra user (scp)", Token(("sub", "pair-1"), ("oid", "oid-2"), ("tid", "t-1"), ("azp", "console"), ("scp", "access_as_user"), ("preferred_username", "erin@x.test")) },
            { "entra user (appid, v1)", Token(("sub", "pair-1"), ("oid", "oid-2"), ("tid", "t-1"), ("appid", "console"), ("scp", "access_as_user"), ("upn", "erin@x.test")) },
            { "okta user", Token(("sub", "erin@x.test"), ("uid", "00u1"), ("cid", "0oaClient"), ("scp", "openid")) },
            { "auth0 user", Token(("sub", "auth0|1"), ("azp", "spa-client"), ("gty", "password")) },
            { "auth0 user, no gty", Token(("sub", "auth0|1"), ("azp", "spa-client")) },
        };

        private static ObservabilityInboxAccess Access(AuthOptions? auth = null)
            => new(new NotificationsHosting(NotificationsMode.Embedded, InboxHostTests.Tenant, true), Options.Create(auth ?? new AuthOptions()),
                Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }));

        [Theory, MemberData(nameof(Machines))]
        public async Task Machine_token_is_not_a_person(string name, ClaimsPrincipal token)
        {
            Assert.True(new AuthOptions().IsMachine(token), name);
            Assert.Equal(InboxAccessResult.NotAPerson, await Access().PersonAsync(token, InboxHostTests.Tenant, Ct));   // no subscriber, no role notices
            Assert.Null(IncidentAssignmentEndpoints.SubjectOf(token, new AuthOptions()));   // not assignable to itself, "me" is nothing
        }

        [Theory, MemberData(nameof(Users))]
        public async Task User_token_is_a_person(string name, ClaimsPrincipal token)
        {
            Assert.False(new AuthOptions().IsMachine(token), name);
            Assert.NotNull((await Access().PersonAsync(token, InboxHostTests.Tenant, Ct)).Person);
            Assert.NotNull(IncidentAssignmentEndpoints.SubjectOf(token, new AuthOptions()));
        }

        [Fact]
        public async Task Custom_rules_replace_the_defaults()
        {
            var auth = new AuthOptions { MachineClaims = [new() { Claim = "acct_type", Value = "service" }] };
            var bot = Token(("sub", "b-1"), ("acct_type", "service"));
            Assert.Equal(InboxAccessResult.NotAPerson, await Access(auth).PersonAsync(bot, InboxHostTests.Tenant, Ct));
            Assert.Null(IncidentAssignmentEndpoints.SubjectOf(bot, auth));
            // The defaults no longer apply once rules are set; and a user without the claim is a person.
            Assert.False(auth.IsMachine(Token(("sub", "sa-1"), ("client_id", "ops-bot"), ("azp", "ops-bot"))));
            Assert.True(auth.IsMachine(Token(("sub", "b-1"), ("acct_type", "service"), ("acct_type", "other"))));
            Assert.False(auth.IsMachine(Token(("sub", "u-1"), ("acct_type", "human"))));
            // An empty list is "not set": the defaults.
            Assert.True(new AuthOptions { MachineClaims = [] }.IsMachine(Token(("sub", "x"), ("gty", "client-credentials"))));
            // A rule with no claim name is dropped, so the defaults stand.
            Assert.True(new AuthOptions { MachineClaims = [new()] }.IsMachine(Token(("sub", "x"), ("gty", "client-credentials"))));
        }


        [Fact]
        public void Invalid_rules_are_dropped_and_never_replace_the_defaults()
        {
            var machine = Token(("sub", "x"), ("gty", "client-credentials"));
            var user = Token(("sub", "u"), ("azp", "spa"), ("preferred_username", "erin"));
            // A blank claim (an empty template variable) is not "rules are set".
            var blank = new AuthOptions { MachineClaims = [new() { Claim = "" }, new() { Claim = "  ", Value = "x" }] };
            Assert.Equal(2, blank.DroppedMachineClaims);
            Assert.True(blank.IsMachine(machine));
            // An empty Value is not a presence check: it would make every user with an azp a program.
            var emptyValue = new AuthOptions { MachineClaims = [new() { Claim = "azp", Value = "" }] };
            Assert.Equal(1, emptyValue.DroppedMachineClaims);
            Assert.False(emptyValue.IsMachine(user));
            Assert.True(emptyValue.IsMachine(machine));   // the defaults stand
            Assert.Equal(1, new AuthOptions { MachineClaims = [new() { Claim = "azp", SameAs = "" }] }.DroppedMachineClaims);
            Assert.Equal(1, new AuthOptions { MachineClaims = [new() { Claim = "azp", Require = [""] }] }.DroppedMachineClaims);
            // A valid rule beside an invalid one still replaces the defaults; presence is a rule with no Value.
            var mixed = new AuthOptions { MachineClaims = [new() { Claim = "" }, new() { Claim = "bot" }] };
            Assert.True(mixed.IsMachine(Token(("sub", "b"), ("bot", "1"))));
            Assert.False(mixed.IsMachine(machine));
            // The same from configuration (Auth__MachineClaims__0__Claim= in a template).
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:MachineClaims:0:Claim"] = "" }).Build();
            Assert.True(configuration.GetSection(AuthOptions.Section).Get<AuthOptions>()!.IsMachine(machine));
        }
        [Fact]
        public void Rules_bind_from_configuration()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:MachineClaims:0:Claim"] = "typ", ["Auth:MachineClaims:0:Value"] = "bot",
                ["Auth:MachineClaims:1:Claim"] = "cid", ["Auth:MachineClaims:1:SameAs"] = "sub", ["Auth:MachineClaims:1:Forbid:0"] = "uid",
            }).Build();
            var auth = configuration.GetSection(AuthOptions.Section).Get<AuthOptions>()!;

            Assert.True(auth.IsMachine(Token(("typ", "bot"))));
            Assert.True(auth.IsMachine(Token(("sub", "c"), ("cid", "c"))));
            Assert.False(auth.IsMachine(Token(("sub", "c"), ("cid", "c"), ("uid", "u"))));
        }
    }
}
