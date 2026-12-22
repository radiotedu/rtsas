# Feature parity with upstream RTSAS

Reference: `radiotedu/rtsas` at commit `0d2d5fc38dab2f07c899c76d78884f8f81ed573c` (cloned read-only during the port). The original checkout was not modified.

| Area | Upstream RTSAS | RTSAS Rattle Edition | Notes |
| --- | --- | --- | --- |
| Native Windows desktop UI | WinForms | WinForms on .NET 10 | English throughout; dark/light theme; rebuilt rounded controls; all pages ported |
| Overview / live monitoring | Yes | Yes | Metrics, service status, channel cards, recent activity, demo button |
| Channels management | Add/edit/delete/duplicate/pause | Yes | Plus legacy RTSAS import and TinyIce import |
| Icecast monitoring | JSON + admin XML | Yes | Probe plan from Rattle core |
| SHOUTcast monitoring | v1 `/7.html`, v2 JSON | Yes | Same; covered by tests |
| Direct ICY probe | Yes | Yes | Used by DirectStream / fallback |
| Embedded streaming server | Yes | Yes | Source auth, listener stats, status JSON/XML, admin XML, listener list/kick, burst, per-listener queues |
| Listener management | Inspect/kick/copy/export | Yes | Local and remote admin; 24h analytics retained |
| Analytics | 24h history, charts, CSV | Yes | Listener, data transfer, latency; metric cards |
| Audit log | Yes | Yes | Filter, export CSV, clear (admin), crash log |
| Remote HTTP API | Yes | Yes | Custom `TcpListener` server; token sessions, RBAC, rate limiting; no URL ACL |
| Remote Console client | Yes | Yes | In-app Remote Console and `--remote` mode in the same executable |
| Users / permissions | Remote users, roles, granular permissions | Yes | SuperAdmin / Standard Viewer / custom; Rattle RBAC masks |
| Settings | Ports, polling, timeout, theme, trusted proxies, passwords | Yes | Plus max listeners per mount and atomic saves |
| Security | Password hashing, DPAPI, auth | Yes | PBKDF2-SHA256 100k, DPAPI secrets, constant-time comparisons |
| TinyIce import | Yes | Yes | Friendly names via Rattle `tinyice-name` |
| Legacy RTSAS config import | Original config location | Yes (read-only) | New app uses its own data directory so the original stays untouched |
| Local demo/mock feed | MockStreamServer | Yes | Loopback `127.0.0.1:8000`; 5 demo channels covering Icecast MP3/AAC+/FLAC, SHOUTcast v2/v1 |
| Update check | Upstream releases | Yes, informational | Does not auto-download/install |
| Tray/minimize | Yes | Yes | Ported settings; icon from upstream asset |
| Installer wizard project | Yes | Not ported | Portable executable; first-run configuration in-app. This is a packaging difference, not a runtime feature loss |
| Localization | Upstream UI | English | Per user request, all UI text is English |
| Rattle core | Not applicable | Hybrid | Pure policy in Rattle → WASM → Wasmtime; UI/network/secrets in .NET host |

## Intentional changes

- Listener writers and queues were rewritten for reliability; see [RELIABILITY.md](RELIABILITY.md).
- The Rattle core is a real compiled WebAssembly module, but the UI and networking are intentionally host-owned because Rattle has no Windows UI/networking stack. This boundary is documented on the About page and in the README.
- Remote API uses a small custom HTTP server instead of `HttpListener` to avoid URL ACL requirements.
- The data directory is `%APPDATA%\RTSAS-Rattle`, separate from legacy RTSAS, so both apps can coexist without touching original files.

## Verification

See the README and [RELIABILITY.md](RELIABILITY.md): 52 automated tests, off-screen rendering of all eight pages with and without the demo feed, and published-executable HTTP smoke tests. The feature table reflects what is implemented in this checkout.
