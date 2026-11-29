# Integration plugins: outbound calls and destinations

An integration plugin (see [extensibility-integrations.md](extensibility-integrations.md)) reaches the outside world through one object only,
`context.Http` (an `IIntegrationHttpClient`). It calls **only the host and port pairs an admin listed for that instance**. The list is per
instance and empty by default, so a new plugin instance can't call anything until someone decides where it may call. The analyzer shipped in the
Extensibility package (`JOI0001`) fails the build of a plugin that uses raw HTTP or sockets instead. The decision is W-27 in the security
whitebook.

## The destination list

An entry is `host`, `port` (default 443), `internal` (default false) and `allowHttp` (default false).

- **At most 20 entries per instance.** One entry per host and port.
- **Host** is a DNS name or an IP literal. Names are stored in lowercase punycode without a trailing dot; IP literals in their canonical form
  (an IPv6 address that carries an IPv4 address is stored as that IPv4 address). Wildcards, CIDR ranges, URLs, user-info and ports in the host are refused.
- **Loopback, link-local (cloud metadata included: 169.254.169.254, Azure's 168.63.129.16, Alibaba's 100.100.100.200), unspecified, multicast, documentation and other reserved addresses can never be listed**, and
  are refused at connection time even if a damaged row lists them. `localhost` can't be listed.
- **`internal`** allows the entry to resolve to a private address (10/8, 172.16/12, 192.168/16, 100.64/10, fc00::/7 and similar). Without it a
  private address is refused. This is stricter than webhooks: a public host must be listed too.
- **`allowHttp`** allows plain `http` to that entry, and needs `internal`. Everything else is `https` only.

### API

`GET` and `PUT /api/v1/tenants/{tenantId}/integrations/instances/{id}/destinations`, body `{ "destinations": [ { "host", "port", "internal", "allowHttp" } ] }`.

- `GET` is for anyone who can read the instance. The response carries the list and the instance's `etag`. The instance DTO has `destinations` too.
- `PUT` replaces the whole list. It is **Admin only, in the deployment's own tenant**, and needs `If-Match` with the instance's etag (428 without,
  412 when the instance changed since it was read). A bad entry is a 400 with `errors["destinations[1].host"]`.
- It is audited as `integrations.destinations.update` (target: the instance id; metadata: `plugin`, `old` and `new`, each a comma-separated
  `host:port` list, with `(internal)` or `(internal,http)` after an internal entry). A refusal is audited as Denied.
- A change **bumps the instance's `Version`** and its tag. A run in flight is cancelled (its calls read the new list anyway), its outcome is dropped (the version
  no longer matches), and the instance runs again at once on the new list. Its state does not change, so an instance that was failing for want of a
  destination recovers without being disabled and validated again. The same list sent again changes nothing.

In the Console, the instance page has a Destinations panel: everyone reads the list, an admin edits it, and a 412 asks for a reload.

## What a call goes through

For every `SendAsync`:

1. The client must be open (a client is made for one run or validation and closed when the plugin call returns; later calls are `Closed`).
2. The URI is absolute, `http` or `https`, with no user-info.
3. **`(host, port)` is checked against the list before any DNS lookup.** An unlisted host never reaches DNS (`NotListed`).
4. `https` is required, or `http` for an entry with `allowHttp`.
5. The plugin's headers: `Authorization`, `Cookie`, `Host`, `Proxy-*`, hop-by-hop headers, `Content-Length` and forwarding headers are refused
   (`HeaderRefused`), as is any header name or value with control characters. A credential is given as a **declared secret name**, never as text:
   `Bearer`, `Basic` or `Header`. The secret is read only after the destination passed, and a name the descriptor doesn't declare is refused.
6. The request body is at most `MaxRequestBytes` (`RequestTooLarge`).
7. The connection is made by the same SSRF guard as webhooks (`SafeHttpClient`): the name is resolved once, **every address** is classified, and
   one blocked address refuses the whole answer (so DNS that mixes public and internal answers can't be used to reach inside). The socket is
   opened to a checked address, so there is no second lookup. Private addresses need an `internal` entry (`PrivateNotInternal`); blocked ones are
   never allowed (`BlockedAddress`). An IPv6 address that carries an IPv4 address (IPv4-mapped, NAT64 `64:ff9b::/96` and `64:ff9b:1::/48`, 6to4 `2002::/16`, IPv4-compatible `::a.b.c.d`, Teredo `2001::/32`) is judged as the IPv4 address it carries, so an AAAA record can't reach metadata or loopback.
8. Redirects are followed by hand, at most `MaxRedirects` hops, **each one checked against the list again** (`RedirectRefused`). A hop to another
   origin (scheme, host or port) drops the credential and the plugin's own headers, keeping only the plain ones (`Accept`, `Accept-Language`,
   `User-Agent`, `Content-Type`). A 303, and a 301 or 302 of a POST, become a GET without a body.
9. The response is buffered, at most `MaxResponseBytes` (`ResponseTooLarge`). `Set-Cookie` is removed from what the plugin sees.
10. The timeout is the request's (default `DefaultTimeout`), at most `MaxTimeout`, never beyond the run; the plugin gets a `TimeoutException`.

A refused call throws `IntegrationEgressException` with the reason and the `host:port` of the request (capped to 253 characters, control characters
removed). The refusal is logged at Warning with the same text. **No credential, header value, query string or body is ever logged or put in an
exception.**

## Configuration

`Modules:integrations:Http:*`:

| Key | Default | |
|---|---|---|
| `DefaultTimeout` | 30 s | when the plugin names none |
| `MaxTimeout` | 120 s | the longest a call may take |
| `MaxResponseBytes` | 10 MiB | |
| `MaxRequestBytes` | 1 MiB | |
| `MaxRedirects` | 3 | |

## Metric

`juice.integration.http.requests{plugin, instance, destination, result}` (`juice_integration_http_requests_total`). `destination` is the list
entry's `host:port`, or `unlisted`: never the host the plugin asked for, so a plugin can't grow the label set. `instance` is the id (N format).
`result` is `ok`, `http_error` (the response was 400 or above; it is still returned), `timeout`, `failed`, or `refused_<reason>` (`notlisted`,
`blockedaddress`, `privatenotinternal`, `schemerefused`, `redirectrefused`, `headerrefused`, `responsetoolarge`, `requesttoolarge`,
`closed`). A rising `refused_notlisted` for an instance means its plugin calls somewhere nobody listed: read the Warning (it names the host), then
list it or fix the plugin.

## Upgrade and rollback

- The migration `IntegrationsDestinations` adds `integration_instances.destinations jsonb NOT NULL DEFAULT '[]'` (also in
  `deploy/migrations/integrations.sql`, idempotent). **Instances that existed before it get `[]`, so every outbound call is refused until an admin
  lists a destination.** Nothing else about them changes: their state, validation and checkpoints stay.
- **Rollback:** an older build ignores the column (it is additive, with a default), so rolling back needs no schema change. An older build has no
  outbound client, and the destination lists are kept for the next upgrade.
- A site that applies migrations by hand (`Database:Migrate=false`) runs the script before starting the new build, as for every module migration.

## Known gaps

- Database and broker drivers (SQL Server, PostgreSQL, AMQP) open sockets that neither the analyzer nor this client governs (W-27, Q1).
- A plugin is trusted, compiled-in code: reflection and native code are left to review.
- The list is read as it is now for every call, every redirect hop and every new connection (not snapshotted), so a removed host is refused on the plugin's next call, even from a run or validation that outlived its timeout. A list that can't be read allows nothing. What a change does not do is stop a plugin that is already running: the run is cancelled, a validation that timed out keeps running until the plugin returns (its calls are refused meanwhile).
