using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// H2 (W-31): the API's bearer authentication with the configured role and name claims, on self-signed test tokens (no stack).
    /// The signing key, issuer and audience are the ones the production wiring validates; only the key source differs (no discovery).
    /// </summary>
    public class AuthClaimsTests
    {
        private const string Issuer = "https://idp.test/realm";
        private const string Audience = "juice-platform";
        private static readonly SymmetricSecurityKey Key = new("0123456789abcdef0123456789abcdef0123456789abcdef"u8.ToArray());

        private static async Task<ClaimsPrincipal?> AuthenticateAsync(string token, Dictionary<string, string?>? settings = null)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
            var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration);
            services.AddPlatformAuthentication(configuration);
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                // No discovery in a unit test: the signing key and issuer are set directly. Audience, lifetime and signature are checked as in production.
                o.TokenValidationParameters.IssuerSigningKey = Key;
                o.TokenValidationParameters.ValidIssuer = Issuer;
                o.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.HmacSha256];
            });
            await using var provider = services.BuildServiceProvider();
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Request.Headers.Authorization = "Bearer " + token;
            var result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            return result.Succeeded ? result.Principal : null;
        }

        private static string Token(Action<JsonObject> claims, string audience = Audience, DateTime? expires = null)
        {
            var payload = new JsonObject { ["sub"] = "u-1" };
            claims(payload);
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer, Audience = audience, Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
                Claims = payload.ToDictionary(p => p.Key, p => (object)JsonSerializer.Deserialize<object>(p.Value!.ToJsonString())!),
            });
        }

        private static Dictionary<string, string?> Claims(string role, string name) => new() { ["Auth:RoleClaim"] = role, ["Auth:NameClaim"] = name };

        [Fact]
        public async Task Defaults_UnchangedTokens_RolesClaimArray_PreferredUsername()
        {
            var principal = await AuthenticateAsync(Token(c => { c["roles"] = new JsonArray("operator", "viewer"); c["preferred_username"] = "erin"; }));
            Assert.NotNull(principal);
            Assert.True(principal.IsInRole(Roles.Operator));
            Assert.True(principal.IsInRole(Roles.Viewer));
            Assert.False(principal.IsInRole(Roles.Admin));
            Assert.Equal("erin", principal.Identity!.Name);
            Assert.Equal("erin", principal.Actor());
        }

        [Fact]
        public async Task ConfiguredRoleClaim_AsAnArray()
        {
            var principal = await AuthenticateAsync(Token(c => { c["groups"] = new JsonArray("everyone", "admin"); c["email"] = "a@x.test"; }), Claims("groups", "email"));
            Assert.NotNull(principal);
            Assert.True(principal.IsInRole(Roles.Admin));
            Assert.False(principal.IsInRole(Roles.Operator));
        }

        [Fact]
        public async Task ConfiguredRoleClaim_AsOneString()
        {
            var principal = await AuthenticateAsync(Token(c => c["groups"] = "viewer"), Claims("groups", "email"));
            Assert.NotNull(principal);
            Assert.True(principal.IsInRole(Roles.Viewer));
            Assert.False(principal.IsInRole(Roles.Admin));
        }

        [Fact]
        public async Task ConfiguredNameClaim_IsTheActor()
        {
            var principal = await AuthenticateAsync(Token(c => { c["groups"] = "admin"; c["email"] = "alice@x.test"; c["preferred_username"] = "not-me"; }), Claims("groups", "email"));
            Assert.NotNull(principal);
            Assert.Equal("alice@x.test", principal.Identity!.Name);
            Assert.Equal("alice@x.test", principal.Actor());
        }

        [Fact]
        public async Task ConfiguredNames_DefaultClaimsGrantNothing()
        {
            // A token with the default claim names, against a deployment configured for groups/email: the default `roles` claim is just a claim.
            var principal = await AuthenticateAsync(Token(c => { c["roles"] = new JsonArray("admin"); c["preferred_username"] = "mallory"; }), Claims("groups", "email"));
            Assert.NotNull(principal);
            Assert.False(principal.IsInRole(Roles.Admin));
            Assert.NotEqual("mallory", principal.Identity!.Name);
        }

        [Theory]
        [InlineData("roles", "groups")]
        [InlineData("groups", "roles")]
        public async Task RoleInTheWrongClaim_IsRefused(string tokenClaim, string configured)
        {
            var principal = await AuthenticateAsync(Token(c => c[tokenClaim] = new JsonArray("admin")), Claims(configured, "email"));
            Assert.NotNull(principal);
            Assert.False(principal.IsInRole(Roles.Admin));
        }

        [Fact]
        public async Task OtherClaims_NeverBecomeRoles()
        {
            var principal = await AuthenticateAsync(Token(c => { c["scope"] = "admin"; c["role"] = "admin"; c["azp"] = "admin"; c["groups"] = "staff"; }), Claims("groups", "email"));
            Assert.NotNull(principal);
            Assert.False(principal.IsInRole(Roles.Admin));
        }

        [Theory]
        [InlineData("Admin")]
        [InlineData("ADMIN")]
        public async Task RoleValue_MatchesCaseInsensitively(string value)
        {
            var principal = await AuthenticateAsync(Token(c => c["groups"] = new JsonArray(value)), Claims("groups", "email"));
            Assert.NotNull(principal);
            Assert.True(principal.IsInRole(Roles.Admin));
        }

        [Theory]
        [InlineData(" admin")]
        [InlineData("admin2")]
        [InlineData("administrator")]
        [InlineData("realm-admin")]
        public async Task RoleValue_StaysExact(string value)
        {
            var principal = await AuthenticateAsync(Token(c => c["groups"] = new JsonArray(value)), Claims("groups", "email"));
            Assert.NotNull(principal);
            Assert.False(principal.IsInRole(Roles.Admin));
        }

        [Fact]
        public async Task BlankSettings_FallBackToTheDefaults()
        {
            var principal = await AuthenticateAsync(Token(c => { c["roles"] = "admin"; c["preferred_username"] = "erin"; }), Claims(" ", ""));
            Assert.NotNull(principal);
            Assert.True(principal.IsInRole(Roles.Admin));
            Assert.Equal("erin", principal.Identity!.Name);
        }

        [Fact]
        public async Task WrongAudience_ExpiredToken_BadSignature_AreRefused_WhateverTheClaims()
        {
            var settings = Claims("groups", "email");
            Assert.Null(await AuthenticateAsync(Token(c => c["groups"] = "admin", audience: "another-api"), settings));
            Assert.Null(await AuthenticateAsync(Token(c => c["groups"] = "admin", expires: DateTime.UtcNow.AddMinutes(-10)), settings));
            var token = Token(c => c["groups"] = "admin");
            var parts = token.Split('.');
            Assert.Null(await AuthenticateAsync($"{parts[0]}.{parts[1]}.{new string(parts[2].Reverse().ToArray())}", settings));
        }
    }
}
