# Changelog

## v0.1.25 — initial public release

- LAN/IP and bundled no-adapter EasyTier, Steam friend discovery and invitations.
- Save-and-resume with remembered room code; host-triggered Quick SL keeps the EasyTier route during a successful handoff.
- Vanilla Dread lobby and unlock rules; up to nine-player room layout and serialization.
- Network topology, route list, chat and combat log; teammate latency and loss below the HP bar for the host.
- Room dialogs use the installed game's Simplified Chinese font. Name priority: custom nickname, local Steam friend alias, Steam persona, then fallback.
- Diagnostic logs omit room codes, addresses and Steam IDs.

Compatible test baseline: **Steam public-beta v0.114.0, Windows x64 and Linux x64**. The latest changes were checked with local logic, serialization, native-font and multi-row GUI fixtures. Not every configuration has been tested in live Steam multiplayer.
