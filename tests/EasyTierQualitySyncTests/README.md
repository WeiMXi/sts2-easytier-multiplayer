# Native network-quality synchronization

Run on Linux with .NET 9, Godot 4.5.1 Mono, iproute2 and unprivileged network namespaces enabled.

```bash
GODOT=/path/to/godot bash tests/EasyTierQualitySyncTests/run.sh /path/to/data_sts2_linuxbsd_x86_64 /path/to/sts2_lan_connect.dll
```

The packaged mod PCK must be next to its DLL. Pass the game PCK as a third argument if it is outside the game root. Set QUALITY_SYNC=1 to include this in scripts/test-all.sh full.

The fixture creates an idle managed session without starting the transport. Two native ENet hosts run inside an isolated loopback namespace. Synthetic heartbeat samples verify the roster, F9 tabs, in-run badge, sample expiry, host replacement and cleanup. A missing final assertion fails the run even if Godot exits successfully.
