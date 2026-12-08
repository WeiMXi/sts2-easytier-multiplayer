# Changelog

## v0.1.29
- Restores the original four default community nodes for out-of-the-box remote play; preserves explicit preferences, including all nodes disabled.
- Keeps friend-of-member discovery for fresh lobbies and original-save resumes.

## v0.1.28
- Community nodes no longer activate by default. The first attempt to play remotely without configured peers opens node settings; local LAN play is unchanged. Explicitly saved choices and custom bootstrap files are preserved.
- A Steam friend of a current member can discover and join a fresh Standard or Dread lobby, even without a direct friendship with the host. The host authorizes fresh joins.
- Original save members can discover a resumed lobby through a current Steam friend with the remembered room code. Joins still use the host's EasyTier connection and the original save roster.

## v0.1.25 — initial public release

- LAN/IP and bundled no-adapter EasyTier, Steam friend discovery and invitations.
- Save-and-resume with remembered room code; host-triggered Quick SL keeps the EasyTier route during a successful handoff.
- Vanilla Dread lobby and unlock rules; up to nine-player room layout and serialization.
- Network topology, route list, chat and combat log; teammate latency and loss below the HP bar for the host.
- Room dialogs use the installed game's Simplified Chinese font. Name priority: custom nickname, local Steam friend alias, Steam persona, then fallback.
- Diagnostic logs omit room codes, addresses and Steam IDs.

Compatible test baseline: **Steam public-beta v0.114.0, Windows x64 and Linux x64**. The latest changes were checked with local logic, serialization, native-font and multi-row GUI fixtures. Not every configuration has been tested in live Steam multiplayer.
