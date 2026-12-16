# Global API Keys

Reign takes every provider key from DwemerDistro's Global API Keys store. It has no keys of its own: settings,
the installed vault, the settings save and the API Settings page never hold a key value. Add and edit keys in
DwemerDistro (Dashboard **Global API Keys**, http://localhost:8081/Dwemer-Dashboard/#home-api-keys, or the
Launcher **API Keys** tab). For each slot Reign stores at most a reference (`globalKeyBindings: {slot: {keyId,
provider, origin}}`) and reads the key's current value at each outbound request. It never caches, logs or returns
a key value.

A key value left by an older build (a "Reign-only key") is dropped the first time settings load: it is removed from
`data/settings.json` and the installed vault, never used and never migrated.

## Which key a slot uses

Each outbound request resolves its slot in this order:

1. **Chosen global key.** The global key bound to the slot, with the checks below. A choice is only needed when
   several global keys match.
2. **Automatic global key.** When the slot is unbound, Global API Keys is connected, and the store's status lists
   exactly one key marked `configured: true` with the slot's provider and origin (see Slots), and every destination
   of the request has that origin, Reign resolves and uses that key. The choice is made again for every request and
   is never saved as a binding. With zero or several matching keys nothing is chosen automatically.
3. **No key.** The feature's usual missing-key message applies; it points to Global API Keys.

A chosen or automatic global key that cannot be resolved (DwemerDistro stopped, key removed or changed) refuses the
request with a fixed error before anything is sent; it never falls back to sending without a key.

When the store's status cannot be read (DwemerDistro stopped, or Global API Keys not set up), no automatic key can be
chosen, so an unbound slot goes straight to step 3. Features that need a key show their missing-key message, and the
custom endpoint (`apiKey`) is called without a key, as a keyless local endpoint is. Status results (failures
included) are kept for 5 seconds. If a custom endpoint must never be called without a key, choose its global key.

The store's status metadata (key ids, providers, origins, labels, previews and the provider catalog, never a value) is
kept in memory for 5 seconds and shared by every presence check and automatic choice. Concurrent requests wait for the
single status call in flight (bounded by its 15-second deadline). Key values are resolved on every request and never
cached. Any choice or unbind discards the cached metadata. Local (`127.0.0.1`/`localhost`) chat endpoints are accepted
as configured without consulting the store. Per request: a chosen key makes one `resolve`; an automatic key makes one
`resolve` plus, at most once per 5 seconds for the whole server, one `status`; a slot with no key makes at most that
shared `status` call. A key supplied in a single request's payload (`apiKey`, custom endpoint only) is still sent
where that request names; it is never stored.

## Slots

| Slot | Provider | Origin |
|---|---|---|
| `openRouterApiKey` (chat and OpenRouter images) | `openrouter` | `https://openrouter.ai:443` |
| `ploofyApiKey` (text only) | `ploofy` or `custom_openai` at the same origin. Automatic selection prefers dedicated Ploofy keys. | `https://ploofy.ai:443` |
| `nanoGptApiKey` (chat and NanoGPT vision) | `nano_gpt` | `https://nano-gpt.com:443` |
| `portraitNanoGptApiKey` | `nano_gpt` | `https://nano-gpt.com:443` |
| `portraitAtlasApiKey` | `atlascloud` | `https://api.atlascloud.ai:443` |
| `ollamaCloudApiKey` | `ollama_cloud` once the store's catalog lists it; until then also `custom_openai` (dedicated keys win when both match) | `https://ollama.com:443` |
| `apiKey` (custom endpoint) | the live catalog provider whose fixed origin equals the `apiUrl` origin (for example `openai`), otherwise `custom_openai` | exact origin of `apiUrl` |

Every slot is representable in the store: fixed providers pin their origin, and `custom_openai` keys carry the exact
origin entered in DwemerDistro. Both enrollment paths include `ollama_cloud` and `ploofy`. For dedicated Ploofy keys, use an updated DwemerDistro with Ploofy in its provider catalog. Updating or repairing Reign refreshes its enrollment in the shared distro. Older enrollments can still use a custom OpenAI key at the exact Ploofy origin. Reign keeps the endpoint fixed even when the key catalog allows other origins. The NanoGPT chat and image slots share the same matching key. `qdrantApiKey` is local
vector configuration, not a provider key, and is unchanged. Every destination of a chosen or automatic global key,
including a request's `apiUrl` override, must have the key's origin. Codex subscription requests never resolve a key.

## Connecting Reign to Global API Keys

**DwemerDistro (default).** Reign install, update, and repair enroll the server automatically. The server manager stages a fresh `reign` consumer token, stores it in
`/etc/reignserver/global-keys.json` (root:dwemer 0640, outside `data/`), commits it, and starts the
`ddistro_keys_api` socket. The providers Reign may use are declared in `distro-product.json` at the repository root. A failure keeps any previous connection and only warns. Use Repair to retry enrollment. DwemerDistro's startup restarts the socket whenever a consumer is enrolled.

**Dedicated `ReignServer` distro (alternative).** For first-time setup run `scripts/Connect-GlobalKeys.ps1`
from Windows after installing both distros. This selects `DwemerAI4Skyrim3` for the launcher. The launcher
keeps its socket available with `ddistro_keys_api hold`. A successful dedicated server deployment, tester
upgrade or launcher startup runs `-RefreshExisting` only for the same opted-in installation. Missing
enrollments and opt-outs remain disconnected. Other stores, consumers, custom endpoints and key bindings
are left alone. An unavailable store produces a warning. Start or update DwemerDistro and relaunch Reign.

The only requested providers come from the installed `distro-product.json`. The controller compares the
authenticated broker list with that manifest. Current access requires no write. For older installations
without a grant receipt, Reign recognizes only the standard eight providers or the same set with Ploofy.
New enrollments record the approved provider IDs alongside the root-owned credential. Automatic changes
require an exact match with that previous set and an additive manifest change. A restricted or unfamiliar
list needs manual review. A catalog missing an approved provider blocks the upgrade before registration.

DwemerDistro stages a token alongside the existing one. During an upgrade `reignctl global-keys-enroll`
rechecks the old grant and verifies the staged grant before writing the local file (root:reign 0640).
Only a confirmed pre-write failure permits automatic discard of this run's stage. If committing fails,
follow the reported stage-specific commit instruction. If the write outcome is uncertain, preserve both
grants until an administrator verifies which enrollment was stored. Never discard a possibly active stage
based on its age. The launcher record is replaced atomically only when an explicit connection changes it.

Before sending the token Reign checks that the config file and `/etc/reignserver` are root-owned and not writable by
others, that `/mnt/wsl/dwemerdistro-keys` and its socket are root-owned with no replaceable ancestor, and that the
listening peer is root. Writes and replies are bounded.

## UI and routes

Each provider key row in API Settings shows the key in use (`Using global key <label>`, `Using global key <label>
automatically`, `<n> matching global keys: choose one`, `No key: add one for <provider> in DwemerDistro Global API
Keys`, or why Global API Keys is unavailable) and a **Manage keys in DwemerDistro** link. When several keys match, or
a key is already chosen, the row shows the matching keys, **Use key** and, for a chosen key, **Use automatic**. A
choice refreshes only its own row, so other unsaved settings stay. For the custom endpoint a key is chosen only for the
saved API URL shown: with an unsaved URL, **Use key** sends nothing and asks for **Save Changes** first.

`GET /api/global-keys` returns masked rows (optionally `?slot=`). Each row carries `source` (`global_bound`,
`global_auto` or `none`), `autoCandidates` (matching configured global keys) and, for `global_auto`, `autoKey` with
the key's id, label and preview only. `POST /api/global-keys/save` accepts only `mode: "bind"` with a listed key of the
slot's provider and origin; keys are never created or edited from Reign. `/api/global-keys/save`, `/unbind` and
`/api/settings/clear-key` for a bound slot (which unbinds it) are refused unless all of these hold:

- The request has the `X-Reign-Keys: 1` header.
- `Origin` exactly matches the host.
- The caller is local: either a loopback direct peer, or Apache's `X-Reign-Peer`/`X-Reign-Host` (always overwritten by
  the vhost) showing loopback or the exact WSL default gateway on port 8089.

`X-Forwarded-*` headers are never trusted. Each choice carries the binding the page saw (`expectedKeyId`) and, for the
custom endpoint, the URL shown (`expectedApiUrl`, refused with `endpoint_changed` unless its origin is the saved
`apiUrl` origin). Choices are serialized and checked again before the reference changes. A concurrent change returns
`conflict`; a choice that cannot be recorded locally returns `saved_not_bound` and is not retried.

## Starting with a saved key

The dedicated ReignServer launcher and tester shortcut check the key database only for an installation already connected to DwemerAI4Skyrim3. If the registered PostgreSQL 17 dwemer cluster is down, configured for automatic startup and its socket is free, the launcher starts that cluster and checks readiness. Manual and disabled clusters stay untouched.

After Reign becomes healthy the launcher checks the existing enrollment and verifies the saved key selection using local metadata. A warning leaves Reign running. Check DwemerDistro and API Settings before sending dialogue. This check does not send a provider request or choose a replacement key.
