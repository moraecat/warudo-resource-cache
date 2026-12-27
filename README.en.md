# Warudo Resource List Cache

[한국어](README.md) · **English** · [日本語](README.ja.md)

**[Download the latest version · ResourceListCachePlugin.cs](https://github.com/moraecat/warudo-resource-cache/releases/latest/download/ResourceListCachePlugin.cs)** · [0.4.1 release notes](https://github.com/moraecat/warudo-resource-cache/releases/tag/v0.4.1)

A Warudo Playground plugin for faster Source pickers and more reliable Steam Workshop previews. It reuses local and Workshop lists for props, environments, characters and particles.

## Install or update

**Tested with Warudo Pro 0.15.4.** This version uses internal APIs including `ResourceListMemoryCache`. It may fail to compile or load on other versions of Warudo.

1. Save your scene and quit Warudo.
2. Download `ResourceListCachePlugin.cs` above and place it in `Warudo_Data/StreamingAssets/Playground/` under your Warudo installation. Replace any previous version and keep only one copy.
3. Start Warudo and look for **Resource List Cache** in the plugin list. Search for `[ResourceListCache]` in `Player.log` for diagnostics.

To uninstall, quit Warudo, remove the script and restart. Playground scripts run without a sandbox. Please review [the source](ResourceListCachePlugin.cs) before installing.

## What's new in 0.4.1

- **Lists** — Reopening the picker reuses the in-memory catalog that Warudo updates when files change. Local props in other plugins’ private folders are filtered out. While the catalog is loading, the plugin can still use its name cache and three-second list cache.
- **Thumbnails** — For supported `.warudo` files, workers read just the metadata containing the icon. Concurrent requests for the same file share the work. Calls that require Warudo's native mod loader still run one at a time on the main thread.
- **Workshop** — A local miss can no longer block the Workshop lookup. If an installed item has no usable icon, the plugin downloads and caches its Steam preview. The first download requires internet access. Props in the same pack may share one preview. Local files without icons may still show an empty card.

## Cache management

Both caches live under `%USERPROFILE%/AppData/LocalLow/HakuyaLabs/Warudo/`. Quit Warudo before removing either one to reset it.

- `moraecat_thumbnail_cache/` — File path, modification time and size identify thumbnails. Memory is capped at 32 MiB. Startup cleanup removes entries unused for 60 days and trims the disk cache to 300 MiB.
- `moraecat_resource_name_cache.json` — Display names for fallback scans.

[Development notes and test results in Korean](https://moraecat.me/blog/warudo-source-caching/)

---

[moraecat](https://github.com/moraecat) · MIT
