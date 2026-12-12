# Verifying the 1.5.0 source candidate

The current Android application is `com.rdp.sync`, version 1.5.0 (23). The Windows client targets .NET 9 and win-x64. Validate the exact candidate SHA on [GitHub Actions](https://github.com/Shermanxwz/rdpsync/actions). A green run for an earlier commit cannot establish that a later change worked. The original Preview 3 evidence below is retained for historical comparison.

## Current acceptance checks

| Workflow | What must actually happen |
| --- | --- |
| [Android CI](../.github/workflows/android.yml) | Build pinned native libraries and both APK variants, verify app identity, JNI and alignment, run native checks, unit tests and lint. The cross-client test must execute in the XML report. |
| [Windows CI](../.github/workflows/windows.yml) | Audit first-party dependencies, generate local RDP wrappers, restore verified terminal assets, build and test, then launch the published app in temporary storage. Inspect the JSON steps as well as the six PNGs. |
| [Product UI](../.github/workflows/product-ui-emulator.yml) | Test phone and expanded layouts, keyboard and settings controls, SSH profile navigation, an emulator SSH session using Keystore, directory listing and real Ubuntu IME input. |
| [Android RDP](../.github/workflows/emulator.yml) | Connect to a temporary remote desktop and check frame changes, input, resizing, IME behavior and weak-link recovery. |
| [API 29](../.github/workflows/api29-layout-emulator.yml) | Measure immersive fullscreen behavior and usable space above the keyboard on an older Android version. |
| [GNOME RDP](../.github/workflows/gnome-emulator.yml) | Verify a real Wayland test surface through headless extension and mirror modes. Display geometry alone cannot satisfy the visual oracle. |
| [xrdp transfers](../.github/workflows/xrdp-file-emulator.yml) | Exercise real clipboard file transfer, the redirected drive, read-only and write grants, revocation and storage edge cases. |
| [Resize comparison](../.github/workflows/reference-resize.yml) | Compare the pinned FreeRDP client with a controlled upstream baseline. |
| [Public source privacy](../.github/workflows/public-source.yml) | Check tracked files and intermediate changes, including authorship, without printing matching secret content. This automated check has a limited rule set. |

### Cross-client and desktop evidence

- Kotlin and .NET use a shared temporary WebDAV service and SSH peer. The test covers both RDP and SSH metadata, stale writes and credential exclusion. The .NET probe links client protocol sources. The WPF desktop runs separately on Windows.
- Both RDP implementations must reject a stale merge and a first-write collision without retrying an unconditional PUT. Windows additionally checks the record count and order in SQLite. Explicit Upload retains its overwrite behavior.
- The SSH fixture accepts two successful logins per native client. It checks the initial 96 × 24 terminal, a resize to 105 × 36, an input sequence and an unchanged home directory. Android also checks the first host key against a separate fixture channel and reopens a saved credential via Android Keystore.
- Windows desktop acceptance starts from an empty data directory. It tests WebDAV provisioning, DPAPI storage, cancellation and account changes, card ordering, theme changes, the RDP tab, the SSH profile editor, the offline WebView2 page and an actual SSH session. The local peer exposes no OS shell.
- The Windows RDP peer listens on loopback, checks the X.224 request, and requires TLS and CredSSP with a per-run login. An ephemeral non-CA certificate is trusted for the test VM and removed in cleanup. The ActiveX client must display the first color, send a key, and display a second color returned by the peer. Inspect `05b-authenticated-rdp-pixels-and-input` and `rdpPeer` in the JSON. The peer records only request length and test outcomes.
- Read the XML, JSON and server checks together. A screenshot can show a usable control but cannot establish authentication. Input must return through the remote path. No production host, personal account or persistent password is required.

### Limits

The emulator has a virtual display, network and keyboard. Physical handset graphics, cellular roaming, vendor IMEs and real device storage permissions still need device-specific validation. A synthetic desktop does not reproduce a Windows domain, enterprise gateway or a full Windows user session. CI does not publish an installer or an official APK from a pull request. The tests make no guarantee about a specific external WebDAV implementation or its backup policy.

---

## Historical Preview 3 acceptance contract

Baseline release: `b0828910fa6ff4057e7a0825f8c3508e17b255c1` / Preview 2.
RDPDR Shared-space, broker and product-UI changes were developed after this
baseline; previous release results do not validate them. Each candidate requires
its own exact-commit evidence. The release notes and generated CI reports identify
the accepted commit, actual results and remaining limitations. The first coherent local
Kotlin/Javac + JVM/lint snapshot passed 141 tests on 2026-10-30, before subsequent
session integration and selected-object lease fixes. Native host checks and
source-pin tests are likewise scoped snapshots, not new Android/RDPDR acceptance.

Required evidence is the actual xrdp filesystem mount/IRPs and byte hashes,
read-only/explicit-RW consent, concurrent local operations and identity-safe SAF
selection, stalled-peer plateau/resume/cancel, truthful GNOME non-acceptance status (explicit rejection/unsupported versus unconfirmed),
existing security/input/rendering gates, and the finite rendered UI matrix. Final
CI must bind the new exact commit and Preview 3 APK; no persistent signing key or
user-server configuration is introduced. See [design contract](SHARED_DRIVE_DESIGN.md).


## Historical build identity

- FreeRDP: **3.32.2**, exact commit `97eff6ddfbbfaa8e42a126d362686bd001ff8bdc`.
- OpenSSL: **3.5.9 LTS**, archive SHA256 `603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a`.
- SDK/target 35, minimum 26, NDK 28.0.13004108, JDK 21.
- RDPDR/autodetect requires the RDPSND `sys:fake` protocol dependency. Only that fake backend is built; real audio backends and microphone input are disabled, and the actual post-load settings must retain no playback/capture or redirected devices.
- Remote desktop scale is currently fixed at 100%; resolution and local zoom are independently adjustable, but there is no separate remote DPI selector.
- Sessions default to immersive fullscreen with one accessible 48dp menu handle. Bordered tools are opt-in; in landscape they retain the compact 56dp layout. Cutouts and non-hideable caption bars stay excluded. Temporary system-bar/IME occlusion changes only local crop and control placement, not the remote fit size. Original bar visibility/behavior is restored when leaving the session.
- Preview 3 application ID `com.rdp.sync.preview3`, versionCode 15, versionName `1.2.0-preview.3-debug`, ARM64 user APK; x86_64 separately built for emulator tests.
- Development signing only. `verify-apk.py` records package/version/ABIs/SHA256/signing certificate and verifies all defined JNI symbols, ELF architectures, dependency closure, 16 KiB ELF and ZIP alignment.

FreeRDP was upgraded rather than shipping the old 3.9.0 pin: vendor [GHSA-rrp5-666j-g6gp](https://github.com/FreeRDP/FreeRDP/security/advisories/GHSA-rrp5-666j-g6gp) covers a relevant DRDYNVC allocation issue fixed in [3.32.2](https://github.com/FreeRDP/FreeRDP/releases/tag/3.32.2). OpenSSL's [official downloads](https://openssl-library.org/source/) identify 3.5 as the supported LTS series.

## Automated checks

```sh
bash scripts/build-native.sh
bash scripts/test-native.sh
./gradlew --no-daemon :app:testDebugUnitTest :app:lintDebug :app:assembleDebug :app:assembleDebugAndroidTest
python3 scripts/verify-apk.py app/build/outputs/apk/debug/app-debug.apk
```

Native sanitizer fixtures execute the production bridge code against exact upstream structures with mocked Android/JNI/event surfaces: primary-GDI damage ownership; disjoint skipped-paint union; padded source/bitmap strides; RGB conversion; equal-area orientation swaps; stale bitmap rejection; unlock failure retaining damage; input edge ordering and extended scancodes; nonblocking overflow; capability bounds; freshness of actual network reports; JNI private runtime-directory initialization and idempotence.

A separate-translation-unit **Clang `-O2`** regression invokes the production context factory and verifies its session binding survives the upstream allocator's `malloc` annotation. The previous allocator-return-only binding is a failing negative control: its store was optimized away. The real Android runtime gate also checks the owner/session relationship, certificate callback and external certificate management before networking.

Pure Kotlin tests cover resolution bounds/profile preservation, adaptive hysteresis/cooldown/stale/repeated/absent data, resize acknowledgement/timeouts, input ordering/multiple contacts/cancellation/overload, IME composition, and viewport coordinate mapping. Security tests cover certificate parsing/pin matching and stale approval decisions, authenticated-encryption corruption/wrong-key behavior, migration and omitted-versus-empty sync semantics. JVM loopback MockWebServer tests exercise sync semantics and verify malformed secret-bearing responses cannot escape through error messages or exception causes; Android instrumentation exercises genuine Keystore storage and raw durable data.

The Android desktop scenario also requires at least 72% landscape viewport coverage on its fixed emulator, essential control reachability, same-session expanded/compact resizing, and a real software-keyboard show/hide cycle that changes only the local viewport. Measured taps begin only after the desktop is visibly painted and its window has regained focus after dialogs. Uniform interior RGB and newly exposed resized pixels are compared exactly; input latency still includes injection and screenshot/polling overhead.

`Android emulator RDP integration` builds real x86_64 libraries on **standard ubuntu-24.04 GitHub-hosted infrastructure** and uses KVM/API35 plus loopback-only disposable xrdp/Xorg and a synthetic desktop. A separate Android runtime smoke gate first allocates/frees a genuine FreeRDP context without networking, checking app-private HOME/cache initialization and the exact normal/compatibility channel profiles, including dependency loading and cleanup. It tests actual rendered RGB, Android touch-to-server-painted response, IME/held mouse/wheel, real DISP capability and framebuffer acknowledgement, rotation/reentry, compatibility fallback, and a bounded user-space latency/bandwidth proxy. Reports retain exact SHA, logcat, server logs, synthetic screenshots and timing samples. Tests deliberately fail if requested dynamic resolution is not actually applied; a successful send return is not accepted as proof.

A workflow definition or compiled test is **not** a passing emulator result. Consult the exact commit's completed Actions run and its evidence artifact. Raw timing samples reflect emulator/software rendering and test polling, not physical-phone or click-to-photon benchmarks.

The optional local X.224/TLS fixture exercises the actual Android FreeRDP certificate callback with disposable certificates: unknown/changed pins must send no TLS application data; a matching pin may reach the deliberately terminated MCS boundary. This focused test does **not** complete authentication, render a desktop, or replace the hosted real-RDP scenario. See [fixture instructions](../scripts/fixtures/README.md).

## GNOME-native compatibility follow-up

GNOME Remote Desktop is not xrdp. Upstream [GNOME 46.3 rejects clients without the Graphics Pipeline](https://github.com/GNOME/gnome-remote-desktop/blob/46.3/src/grd-session-rdp.c#L1420) unless a server debugging legacy path is enabled. The previously released `v1.1.0-preview` disabled RDPGFX; the follow-up enables the actual FreeRDP software GDI/GFX callbacks and non-AVC codecs instead of merely setting an advertised capability. H.264 remains disabled. No TLS trust or authentication downgrade is used.

The separate `Native GNOME RDP emulator integration` workflow targets two real GNOME 46 per-user modes: headless **EXTEND** and screen-sharing **MIRROR**. Its private network namespace/D-Bus/HOME, synthetic Wayland desktop, loopback relays and disposable NLA credentials never use a user's host. It retains installed package versions/binary hashes, exact tested SHA, actual decoded codec/frame data, input-painted responses and GNOME monitor sizes. EXTEND requires a real received resized frame; MIRROR is not misrepresented as a freely resizable remote monitor. A pinned official client without GFX must reproduce the specific capability rejection, not merely fail to connect.

The first follow-up runtime attempt at `3a3b8f9` failed before the desktop tests: an added offline graphics probe called `gdi_init` before activation had created FreeRDP’s internal cache. The assertion/crash artifacts are retained. The repair keeps the offline gate scoped to real context/security/channel loading; it does not invent cache structs, disable assertions, or add a private upstream API. Actual GDI/GFX decoding, resize, input and cleanup must be proved after real activation by the mandatory GNOME fixture. The official same-version client supplies hash-verified, same-run Progressive pixel samples across input and resize phases. For this synthetic flat-color fixture only, codec-9 reference and Android samples must stay within two levels per RGB channel of the known source color. Raw phase samples remain retained; this is not exact reference equality, a general codec precision guarantee, or permission to relax classic/native source-exact RGB checks.

These definitions are not runtime results. The follow-up's exact-commit GNOME and existing xrdp/fullscreen workflows must complete and their artifacts must be inspected before compatibility is claimed. The old release and its historical xrdp passes do not validate this new path. **GDM/system Remote Login handover is not covered**: server redirects still fail closed, including routing-token/new-credential handovers. A generic transport error alone does not establish a particular GNOME server version or failure stage.

The next core attempt at `fbbdd92` passed Android build/native/JVM/lint gates and the genuine no-network context gate. Its mirror GNOME Android session reached authenticated activation, a 1024×768 frame, successful Progressive codec-9 processing and genuine network reports. The overall runtime result remained failed: Android's first-use system fullscreen coachmark covered the desktop, and the test sampled its View before mounting. The headless reference also exposed a fixture lifecycle error: GTK mapped before a virtual monitor existed. Those red results remain recorded. The follow-up test changes acknowledge only the actually observed system button and wait for the actual View; the headless synthetic window maps only after a real monitor appears. Pixel, resize and input acceptance remain mandatory, with no relaxed tolerances or timeouts.

At `7dc8227`, the headless EXTEND Android display scenario passed actual NLA activation, Progressive codec-9 calibrated pixels, touch/text-painted responses, received DISP resize and same-session rotation. At `585fb40`, both EXTEND and MIRROR display scenarios passed; these are real GNOME results, not inherited xrdp coverage. The combined runs still failed their separate transfer/provider tests before file bytes were exchanged. A test-only provider was repaired to run without a target-app Kotlin class path; an added direct roots query was then correctly denied by the SAF permission boundary. It is removed rather than granting new app permissions: provider discovery and file selection must use the real authorized system DocumentsUI. The original red reports remain unchanged. Genuine GNOME network-characteristics reports were observed, but these runs do not establish automatic quality downgrade/recovery or physical-device performance.

A separate healthy API 29 probe reproduced a real fullscreen layout defect: actual window flags hid both system bars and the visible display frame filled 480×854, while AndroidX 1.15 compatibility insets still reported 28/56-pixel bars and left a 480×770 local canvas. The bounded pre-30 adapter uses actual legacy visibility flags, keeps permanent cutout/caption safety, and reserves only the floating controls' stable bar-safe envelope. Logical remote geometry and the API 30+ path are unchanged. The strict fullscreen/IME/rotation/restoration probe must pass after the repair; earlier software-emulator boot ANRs and stale evidence harvested before test start are explicitly inconclusive, not app passes.

At `89833f9`, the hosted API 29 probe observed a full 1080×1920 portrait canvas and a real IME cycle with stable logical dimensions, but its version-inappropriate gesture-resource lookup stopped the case before landscape. The API 35 classic scenario separately proved transient system bars through actual display-policy state and changed/restored screenshot pixels; app-visible insets intentionally stayed hidden during transient reveal. Its later post-IME color probe hit the deliberate menu overlay, so the complete case remained red. These observations do not replace the still-required complete final gates.

At `183264e`, the headless official client actually painted the same-session 1280×720 resized desktop and newly exposed region, but the old oracle rejected a green sample changing from (0,253,0) to (0,255,0) across frames. Other unchanged source patches also varied within two levels. GNOME 46.3 software encoding uses codec-9 SIMPLE tiles; this observation is not proof of FIRST/UPGRADE refinement. The bounded fixture-only color rule replaces the disproven first-frame permanence assumption while retaining source/codec provenance, every raw phase, exact dimensions and coordinates, new-region/input-painted responses, session identity and original deadlines. The historical failed result remains failed.

## Explicit file-transfer follow-up

The initial implementation uses file-only CLIPRDR snapshots, not a redirected filesystem. It is disabled by default and requires deliberate reconnection to negotiate the channel. Neither automatic text clipboard monitoring nor RDPDR drive/home redirection is enabled. Regular files are supported; folders and virtual documents are not.

Model tests cover immutable private snapshots and hashes, unsafe/colliding names, metadata versus body consent, cancellation-registration races, file-descriptor leases, rollback preservation, provider child containment and no-overwrite exports. Android provider tests use real framework document APIs with a synthetic provider; these are distinct from the planned real DocumentsUI picker and remote-protocol tests. Native tests cover fragmented ingress, request/range/generation validation, cancellation, lifetime budgets and stalled-consumer admission. Host fixtures are not proof of interoperability or real socket memory use.

Outgoing file payload admission is limited to 32 MiB per actual connection, including repeated requests; a separate 1 MiB metadata/control allowance prevents descriptor/size/error-response floods from bypassing that payload limit. Neither allowance resets when a dialog closes, an offer changes or transfer is cancelled. The UI shows remaining payload allowance before staging/publishing and offers an explicit reconnect rather than silently dropping the desktop session. A peer without clipboard snapshot locking can use the first offer and revoke it immediately; publishing a subsequent or replacement snapshot requires an explicit reconnect so stale file-index requests cannot read the replacement. The distinct reconnect-required result preserves staging and does not reset budgets or reconnect automatically. Receiving/private staging limits remain 128 MiB per file, 64 files and 256 MiB total with a 64 MiB free-space reserve. This is a conservative preview limit, not a throughput or large-file parity claim.

The GNOME fixture's new transfer scenario must exercise real GTK URI-list clipboard ownership, GNOME's file-clipboard/FUSE path, actual Android system file selection and a separately selected export directory. A separate pinned xrdp file-clipboard workflow reuses the same strict Android scenario against a genuine X11/FUSE peer; its six runtime tests are independent of the existing fourteen-test classic desktop workflow and the reference resize matrix. Both GNOME modes run seven tests each. A separate synthetic staged-file/native-protocol diagnostic checks byte hashes and between-completed-chunk cancellation without using SAF or touch; it is never counted as a replacement for the still-required physical system-picker/UI roundtrip. Synthetic binary, empty and Unicode-named files require independent SHA256/length checks in both directions, with an existing destination sentinel unchanged and explicit stop/session-revocation checks. Compiling this scenario is not a pass. Current xrdp desktop checks do not by themselves establish file-transfer support, and neither GNOME nor xrdp is a Windows file-manager certification. The exact final workflow results must be recorded before claiming a supported peer.

At `89833f9`, the real Android native-protocol diagnostic passed against GNOME MIRROR and xrdp: a 262,149-byte binary, an empty file and a 31-byte Unicode-named file matched independent lengths/SHA256 values in both directions through the peers' actual FUSE clipboard paths. The 262,180 served bytes left exactly 33,292,252 bytes of the connection's send allowance. Revoking the outgoing offer retained that send allowance. Separately, cancelling receipt after one completed 65,536-byte chunk removed the incomplete inbound stage, and teardown released offers/descriptors. This is protocol/staging evidence, not physical SAF or stalled-TCP memory evidence. The separate xrdp UI case also sent all three SAF-selected files with exact peer hashes, but stopped at export-directory navigation. GNOME's physical-picker case encountered unindexed synthetic Downloads entries, and its display cases exposed test-scheduler failures. All overall red runs remain red; final physical selection, receiving/export and complete mode coverage are still mandatory.

## Classic resize interoperability evidence

The original Ubuntu xrdp **0.9.24** fixture resized its X server from 1024×768 to 1280×720, then the client rejected an UPDATE while still waiting for reactivation synchronization. This failed the Android resized-framebuffer assertion; server dimensions alone were not accepted as success.

A [controlled upstream-client comparison](https://github.com/Shermanxwz/rdpsync/actions/runs/40981333137) at commit `25236532c0e0dcab21bcda5a9567661d0827d5dc` reproduced that failure outside the app with unmodified FreeRDP **3.32.2 X11**, classic GDI/32bpp, no GFX or smart sizing. All four combinations of output-flush waiting and synchronous dynamic channels failed against 0.9.24. With pinned xrdp **0.10.6.1** (`80c52879fead585d6347df5b3c587718adf8f5a5`) and xorgxrdp **0.10.5** (`c2d3cbafebe00be3221f985c06ef6b97f1c63790`), all four passed: same server session/PID, actual 1280×720 client pixels, exact RGB including a newly exposed region, and a post-resize input-painted response while the client remained alive. The reference keeps upstream internal channel build defaults, including AINPUT; it is not a byte-identical Android client profile.

This demonstrates a version-specific interoperability boundary, not exclusive server fault or universal server compatibility. The historical all-failure diagnostic run remains failed overall; those results are not silently reclassified. A [later comparison](https://github.com/Shermanxwz/rdpsync/actions/runs/40986954644) also proved one complete old-server live resize while three old-server clients exited with the reactivation error. That run stayed red: two immediate failure snapshots still showed 1024×768 although subsequently collected metadata showed the same X desktop had resized. The failure is therefore intermittent, not a deterministic negative test.

Subsequent runs explicitly **characterize old-server compatibility per attempt**. An old-server case must either satisfy the same complete pixel/resize/input/liveness checks as a current-server positive, or prove the exact early-UPDATE reactivation rejection after an initially healthy desktop and actual same-UUID/PID server resize, with natural nonsignal client termination. These outcomes are labelled separately: “old server live resize passed in this attempt” and “old interoperability failure reproduced (CLIENT_…),” with the actual guard state and awaited server PDU recorded. A reproduced failure is never counted as a successful resize, and an intermittent success is not a reliability guarantee. All four current-server cases still require successful received pixels, newly exposed desktop pixels, and post-resize input-painted responses.

The negative classification enumerates only FreeRDP 3.32.2's server-receive `FINALIZATION_CLIENT_{SYNC,COOPERATE,GRANTED_CONTROL,FONT_MAP}` phases: the unchanged `update_recv` guard requires ACTIVE before processing an UPDATE. Each later phase must prove all preceding server flags and corresponding transitions, using record timestamps rather than merged stdout/stderr line order. SYNC still requires its precise missing-SYNCHRONIZE warning; all phases require the matching UPDATE/state failure chain and no subsequent ACTIVE/reconnect. In [run 41001680629](https://github.com/Shermanxwz/rdpsync/actions/runs/41001680629), one old-server case had already received SYNCHRONIZE, COOPERATE and GRANTED_CONTROL before an UPDATE arrived while awaiting FONT_MAP. That later-phase failure is not missing synchronization. The then-stricter SYNC-only classifier correctly kept that run red; its original outcome and raw evidence are preserved. Arbitrary finalization states and unrelated errors are not accepted.

Raw case and child exit codes remain separate, and fresh matrix-issued attempt identities prevent stale case reuse. Immediate failure snapshots remain unchanged. A separate read-only, timestamped two-second observation may capture the desktop's asynchronous metadata settling after a protocol failure; it never reconnects the client, infers target dimensions, or replaces the original snapshot. Setup/authentication failures, timeouts, missing or stale evidence, signal/cleanup termination, and unrelated protocol failures remain invalid. `validated-outcomes.json` reports positive and reproduced-failure counts independently. Historical red workflow results are not retroactively changed.

Earlier reference build failures and the development-logging initial-frame timeout are not resize evidence. The mandatory Android fixture now uses the verified pinned current server pair, but its **own exact-commit Android results** remain the acceptance gate. No production synchronization/state checks were relaxed. For old servers affected by this boundary, use a fixed resolution and reconnect deliberately rather than relying on live resize.

The event-driven native transport keeps `WaitForOutputBufferFlush=FALSE` to avoid waiting inside each write for a stalled peer before the owner thread can process lifecycle events. This is a lifecycle design choice, **not a measured FPS improvement**, a strict disconnect-time guarantee, or a bound on the transport BIO's memory. The four-way comparison shows this setting is not necessary for the old-server resize failure.

## Adaptive semantics

- Off by default; explicit opt-in. Manual fixed resolutions remain exact when off.
- Fit-window pixel scales: economy 0.60 (local max30 FPS), balanced 0.80 (max60), sharp1.0 (max60), preserving aspect ratio and bounding dimensions to4096 and area to8MP.
- Downshift after3 sustained new bad observations; at least12s between downshifts. Upgrade after15 healthy observations, at least30s after a change. A repeated aging server report is not counted as multiple fresh measurements.
- Genuine FreeRDP server network-characteristics samples only; missing/zero/stale values remain unknown. Received data volume and a static desktop's FPS are not network-capacity measures. Some servers do not provide these reports.
- Local copy and Canvas draw **CPU submission** times are measured separately; not GPU completion or end-to-end latency. Sustained active render pressure may also reduce resolution.
- Online changes use DISP and await actual framebuffer dimensions. Unsupported caps or an8s acknowledgement timeout retain the current session; explicit reconnect is offered, never automatic quality reconnect loops.

## Remaining limits and safety

- No claim of Microsoft Windows App equivalence. No real handset radio/touch/GPU or Windows-host certification was performed by the cloud-only automated harness.
- RDPGFX is software-decoded into GDI; H.264/hardware video acceleration is not enabled. FreeRDP's experimental MediaCodec path has no documented device fallback and references Android28 APIs unguarded despite this app's API26 support; it also copies decoded YUV through GDI rather than a zero-copy Surface. A supported codec path needs its own tested device matrix before enabling.
- Native touch depends on server RDPEI support; otherwise direct touch uses mouse/wheel compatibility. Server-specific Windows precision, handwriting/pen and native cursor-shape parity are not promised.
- TLS uses explicit per-profile endpoint-bound SHA-256 trust-on-first-use pinning; a new/changed certificate is rejected before authentication. Local passwords migrate to Android Keystore AES-GCM. Default WebDAV profile sync omits passwords into a separate file; explicit legacy sync still contains plaintext passwords and is not end-to-end encrypted. See [security and migration boundaries](../SECURITY.md), including first-use fingerprint verification, key loss and historical plaintext remnants.
- Preview installs alongside the original package, does not copy old profiles automatically and must not require deleting either app. Fresh CI development signers may prevent in-place preview updates. The existing `v1.1.0-preview` tag/Release is historical and immutable; follow-up source is not included in that APK. No production signing key, app-store deployment, server policy change or user RDP connection is performed by these tests.
