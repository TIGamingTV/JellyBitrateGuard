# Changelog

## 0.2.0

- New button on the settings page that measures the server's upload speed and suggests a limit
- Icon and cover image for the plugin catalog

## 0.1.0

First release, for Jellyfin 12.x.

- One shared bitrate limit for all streams, first come, first served
- Versions that do not fit are removed before playback, and apps get a rate limit error if none fit
- A stream that does not fit is refused with 429, even when several start at the same moment
- Slots are freed at once on a normal stop, or after a timeout when a client disappears
- Settings page with the limit, live usage and an opt-in setting to ignore local devices
