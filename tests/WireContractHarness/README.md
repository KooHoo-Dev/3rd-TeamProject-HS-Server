# Wire contract harness

Run from `Server repo` with the .NET 10 SDK. The adjacent `Unity repo` checkout is required because the harness compiles its real `Protocol.cs` into a separate assembly.

```powershell
dotnet restore tests/WireContractHarness/WireContractHarness.csproj --source . -p:NuGetAudit=false -m:1 -nr:false
dotnet build tests/WireContractHarness/WireContractHarness.csproj --no-restore -m:1 -nr:false -p:UseSharedCompilation=false
dotnet tests/WireContractHarness/bin/Debug/net10.0/WireContractHarness.dll
```

No package references or remote NuGet sources are required. Loopback TCP access is required for the WebSocket checks; restricted sandboxes may need permission for the final command.

The harness fails with a nonzero exit code on an assertion or timeout. Its 34 checks cover:

- All 16 DTO property names/types and non-default JSON roundtrips.
- Pure relay host/guest authority, latest input, unknown nested fields, room isolation, 1,000 concurrent input writes/tick drains, host expiration and expired-room admission rejection.
- Failed welcome without ghost membership; host/newcomer welcome and existing-member join; guest input identity replacement and unknown fields; guest snapshot rejection; complete host snapshot relay and exact original JSON text; guest/host leave.
- Fragmented snapshots that split Korean and emoji UTF-8 characters at the 4096-byte receive boundary, retaining exact JSON text.
- RoomHub termination of a remaining guest after host departure, then fresh host admission using the same room code.

The injected welcome-send failure and host-expiration cancellation produce expected server error logs; assertions still require successful completion of their respective recovery/cleanup flows.

Both DTO assemblies use `System.Text.Json` in this harness. Unity's `Newtonsoft.Json` runtime, `RoomClient` gameplay effects, the HTTP/WebSocket upgrade, `RoomHub` tick scheduling/room limits, and slow receivers are outside its coverage.
