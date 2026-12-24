# JellyBitrateGuard

A Jellyfin plugin with one job: limit active streams by their total bitrate, first come, first served. When the available bitrate is used up, no further stream can start.

- One shared limit for the whole server, no per-user limits.
- Running streams are never cut off to make room for a new one.
- A new stream starts only if its full bitrate fits in what is left. Its quality is not lowered to make it fit.

Requires Jellyfin 12.0 or newer.

## Install

1. In the Jellyfin dashboard, open the plugin repositories and add:

   ```
   https://raw.githubusercontent.com/TIGamingTV/JellyBitrateGuard/main/manifest.json
   ```

2. Install **JellyBitrateGuard** from the catalog and restart Jellyfin.
3. Open the plugin's settings and set the total limit. **The limit is off until you do.** Choose a value a little below your real upload speed, because peaks exceed the average.

## Settings

| Setting | Default | Meaning |
|---|---|---|
| Total limit | 0 (off) | Shared by all streams, in Mbps |
| Ignore devices on the local network | Off | Local streams are neither limited nor counted |
| Bitrate for unknown streams | 10 Mbps | Used when Jellyfin does not know the bitrate, such as for some live TV |
| Timeout for silent clients | 300 seconds | Frees the slot of a client that disappeared without stopping |

### Behind a reverse proxy

Before ignoring local devices, add your proxy to **Known proxies** in Jellyfin's networking settings and restart Jellyfin. The proxy must send `X-Forwarded-For`. Without this, every viewer appears to come from the proxy's address. The plugin detects requests with forwarding headers from an unknown proxy, counts them all towards the limit, and shows a warning on its settings page.

## What is counted

| Playback | Bitrate counted |
|---|---|
| Direct play | The file's average bitrate |
| Transcode or remux | The target bitrate, capped near the source bitrate |
| Unknown | The configured value |

When a stream does not fit, apps get the `RateLimitExceeded` error before playback. Apps that start anyway get HTTP status 429.

## Known limits

- Bitrates are estimates, not measured traffic.
- After a lost connection, a slot can stay taken for about 5 to 10 minutes with the default timeout.
- Each device holds one slot, which counts as its highest active stream. Two tabs in the same browser count as one.
- A client that stays paused without reporting to the server loses its slot after the timeout.
- Slots are kept in memory and start empty after a server restart.
- Downloads, DLNA, original files opened through `/Items/{id}/File`, and some direct live TV streams are not counted.

## Development

```
dotnet test
```

To release, set `<Version>` in the plugin's project file, add a section to `CHANGELOG.md`, and push a matching tag such as `v0.1.0`. The release workflow tests, builds and publishes the zip, then updates `manifest.json`.
