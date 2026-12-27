using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
using Warudo.Core;
using Warudo.Core.Attributes;
using Warudo.Core.Persistence;
using Warudo.Core.Plugins;
using Warudo.Core.Resource;
using Warudo.Core.Utils;
using Warudo.Plugins.Core;
using Warudo.Plugins.Core.Utils;
using Warudo.Plugins.Community;
using SW = System.Diagnostics.Stopwatch;

namespace Moraecat.ResourceListCache
{
    // ─── 캐시 스키마 DTO ────────────────────────────────────────────────────────

    /// <summary>영속 캐시 파일 루트.</summary>
    internal class NameCacheFile
    {
        [JsonProperty("version")]
        public int Version { get; set; } = 1;

        [JsonProperty("entries")]
        public Dictionary<string, NameCacheEntry> Entries { get; set; } = new Dictionary<string, NameCacheEntry>();
    }

    /// <summary>파일별 캐시 엔트리. m=mtime(unix ms), l=label.</summary>
    internal class NameCacheEntry
    {
        [JsonProperty("m")]
        public long Mtime { get; set; }

        [JsonProperty("l")]
        public string Label { get; set; }
    }

    // ─── 공유 상수 ────────────────────────────────────────────────────────────────

    /// <summary>두 캐싱 프로바이더가 공유하는 설정 상수.</summary>
    internal static class CacheSettings
    {
        /// <summary>true 이면 쿼리별 최초 1회 원본과 결과를 비교해 불일치를 Warning 로 출력한다.
        /// 2026-08-04 실기 검증 완료 (4개 쿼리 전부 VERIFY OK) — 이후 false 유지.</summary>
        public const bool VerifyAgainstOriginal = false;
    }

    // ─── NameCache ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 파일 경로 → (mtime, label) 영속 캐시.
    /// 미스 또는 mtime 불일치 시에만 ResourceHelpers.ResolveName() 을 호출한다.
    /// </summary>
    internal class NameCache
    {
        private readonly string _filePath;
        private NameCacheFile _data;
        private bool _dirty;

        public NameCache()
        {
            _filePath = Path.Combine(Application.persistentDataPath, "moraecat_resource_name_cache.json");
            Load();
        }

        private void Load()
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    string json = File.ReadAllText(_filePath);
                    NameCacheFile loaded = JsonConvert.DeserializeObject<NameCacheFile>(json);
                    if (loaded != null && loaded.Version == 1)
                    {
                        _data = loaded;
                        if (_data.Entries == null) _data.Entries = new Dictionary<string, NameCacheEntry>();
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ResourceListCache] NameCache load failed, starting fresh: " + e.Message);
            }
            _data = new NameCacheFile();
        }

        /// <summary>
        /// 주어진 절대경로와 mtime으로 label 을 조회/갱신한다.
        /// ResolveName 은 캐시 미스 또는 mtime 불일치 때만 호출된다.
        /// </summary>
        public string GetOrResolve(string absolutePath, long mtime)
        {
            string key = absolutePath.ToLower();
            if (_data.Entries.TryGetValue(key, out NameCacheEntry entry) && entry.Mtime == mtime)
            {
                return entry.Label;
            }

            // 캐시 미스 또는 mtime 불일치 — 비싼 호출
            string label;
            try
            {
                label = ResourceHelpers.ResolveName(absolutePath);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ResourceListCache] ResolveName failed for " + absolutePath + ": " + e.Message);
                label = Path.GetFileName(absolutePath);
            }

            _data.Entries[key] = new NameCacheEntry { Mtime = mtime, Label = label };
            _dirty = true;
            return label;
        }

        /// <summary>
        /// 이번 열거에서 사용된 키 집합만 남기고 해당 쿼리 범주의 구 엔트리를 정리한다.
        /// 범주는 <paramref name="scopePredicate"/> 로 판별하므로
        /// 다른 쿼리(다른 폴더)의 엔트리는 절대 제거하지 않는다.
        /// activeAbsolutePaths 가 비어있어도 (폴더가 비워진 경우) 정상 동작한다.
        /// </summary>
        /// <param name="activeAbsolutePaths">이번 열거에서 실제로 반환된 절대경로 목록.</param>
        /// <param name="scopePredicate">이 쿼리 전용 범위를 판별하는 함수 (소문자 슬래시 정규화된 키를 받음).
        /// true 를 반환하는 엔트리만 pruning 대상이 된다.</param>
        public void PruneAndSave(IEnumerable<string> activeAbsolutePaths, Func<string, bool> scopePredicate)
        {
            // active 집합을 lower-case 화
            HashSet<string> activeKeys = new HashSet<string>(
                activeAbsolutePaths.Select(p => p.ToLower()),
                StringComparer.Ordinal);

            // scope 에 속하면서 active 에 없는 엔트리를 제거한다.
            // 폴더가 비어있어도 (activeKeys.Count == 0) 구 엔트리가 정리된다.
            List<string> toRemove = new List<string>();
            foreach (string key in _data.Entries.Keys)
            {
                if (activeKeys.Contains(key)) continue;
                string normalizedKey = key.Replace('\\', '/');
                if (scopePredicate(normalizedKey))
                {
                    toRemove.Add(key);
                }
            }

            if (toRemove.Count > 0)
            {
                foreach (string k in toRemove) _data.Entries.Remove(k);
                _dirty = true;
            }

            if (_dirty)
            {
                try
                {
                    string json = JsonConvert.SerializeObject(_data, Formatting.None);
                    File.WriteAllText(_filePath, json);
                    _dirty = false;
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[ResourceListCache] NameCache save failed: " + e.Message);
                }
            }
        }
    }

    // ─── CachedLocalProvider ────────────────────────────────────────────────────

    /// <summary>
    /// 로컬 PersistentData 디렉토리용 캐싱 프로바이더.
    /// 원본 PersistentDataDirectory{Prop,Environment,Character,Particle}ResourceProvider 를 교체한다.
    /// </summary>
    internal class CachedLocalProvider : IResourceProvider
    {
        public string ResourceProviderName => "LOCAL_FILES";

        private readonly string _query;
        private readonly string _folder;
        private readonly string _pattern;
        private readonly Func<string, bool> _predicate; // null 가능
        private readonly string _scheme;

        private readonly NameCache _cache;
        private readonly IResourceProvider _original;
        internal IResourceProvider Original => _original;
        internal NameCache Cache => _cache;
        // PruneAndSave 에 전달할 이 쿼리 전용 scope predicate.
        // streamingAssetsPath + "/" + folder + "/" prefix 에 속하는 엔트리만 pruning 대상.
        private readonly Func<string, bool> _scopePredicate;

        private List<Resource> _nativeSnapshot;
        // 3초 메모 캐시
        private List<Resource> _memo;
        private float _memoExpiry;

        // 동등성 검증 — 쿼리별 최초 1회만
        private bool _verified;

        public CachedLocalProvider(
            string query,
            string folder,
            string pattern,
            Func<string, bool> predicate,
            string scheme,
            NameCache cache,
            IResourceProvider original)
        {
            _query = query;
            _folder = folder;
            _pattern = pattern;
            _predicate = predicate;
            _scheme = scheme;
            _cache = cache;
            _original = original;
            // 로컬 폴더 루트: streamingAssetsPath/Props/ 등. 소문자 슬래시 정규화.
            string folderRoot = (Application.streamingAssetsPath + "/" + folder + "/")
                .ToLower().Replace('\\', '/');
            _scopePredicate = key => key.StartsWith(folderRoot, StringComparison.Ordinal);
        }

        public List<Resource> ProvideResources(string query)
        {
            if (query != _query) return null;

            // 픽커가 열리는 순간 = 곧 썸네일 요청이 쏟아지는 순간. 늦게 등록된
            // 썸네일 리졸버(예: Steam 초기화 후의 Workshop용)도 여기서 반드시 래핑.
            ResourceListCachePlugin.BeforeListing();

            // Warudo 0.15's catalog is updated by FsNotify. Never hide a new
            // snapshot behind the old three-second fallback memo.
            if (ResourceListMemoryCache.TryGetLocal(query, out var snapshot))
            {
                if (!ReferenceEquals(_nativeSnapshot, snapshot))
                {
                    // The native watcher classifies by any '/Props/' segment,
                    // including e.g. Plugins/Data/<plugin>/Props. Keep the old
                    // provider's root scope without mutating Warudo's catalog.
                    string root = "/" + _folder + "/";
                    bool InScope(Resource r) => r.uri.LocalPath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
                    _memo = snapshot.TrueForAll(InScope) ? snapshot : snapshot.FindAll(InScope);
                    _nativeSnapshot = snapshot;
                    _memoExpiry = 0;
                    ResourceListCachePlugin.RecordSnapshot("LOCAL", query, _memo.Count);
                }
                return _memo;
            }
            _nativeSnapshot = null;
            return Scan(query);
        }

        private List<Resource> Scan(string query)
        {
            float now = Time.time;
            if (_memo != null && now < _memoExpiry)
            {
                return _memo;
            }

            var sw = SW.StartNew();
            bool warm = _memo != null;

            try
            {
                IEnumerable<FileEntry> entries = Context.PersistentDataManager.GetFileEntries(_folder, _pattern, _predicate);

                List<string> activePaths = new List<string>();
                List<Resource> result = new List<Resource>();

                foreach (FileEntry it in entries)
                {
                    string label = _cache.GetOrResolve(it.absolutePath, it.lastModifiedTime);
                    result.Add(new Resource
                    {
                        label = label,
                        uri = new Uri(_scheme + "://data/" + it.path)
                    });
                    activePaths.Add(it.absolutePath);
                }

                result = result.ToList().UseFilenameForDuplicates();
                _cache.PruneAndSave(activePaths, _scopePredicate);

                sw.Stop();
                Debug.Log(string.Format("[ResourceListCache] LOCAL {0}: {1} items, {2}ms ({3})",
                    _query, result.Count, sw.ElapsedMilliseconds, warm ? "warm" : "cold"));

                // 동등성 자가검증 (최초 1회)
                if (CacheSettings.VerifyAgainstOriginal && !_verified)
                {
                    _verified = true;
                    VerifyAgainstOriginalImpl(result);
                }

                _memo = result;
                _memoExpiry = now + 3f;
                return result;
            }
            catch (Exception e)
            {
                sw.Stop();
                Debug.LogError("[ResourceListCache] CachedLocalProvider error for " + _query + ": " + e);
                // 폴백: 원본 프로바이더에 위임
                try
                {
                    return _original.ProvideResources(query);
                }
                catch (Exception e2)
                {
                    Debug.LogError("[ResourceListCache] Fallback also failed for " + _query + ": " + e2);
                    return null;
                }
            }
        }

        private void VerifyAgainstOriginalImpl(List<Resource> cached)
        {
            try
            {
                List<Resource> orig = _original.ProvideResources(_query);
                if (orig == null) orig = new List<Resource>();

                if (orig.Count != cached.Count)
                {
                    Debug.LogWarning(string.Format("[ResourceListCache] VERIFY MISMATCH {0}: cached={1} orig={2}",
                        _query, cached.Count, orig.Count));
                }

                List<string> cachedLabels = cached.Select(r => r.label).OrderBy(l => l, StringComparer.Ordinal).ToList();
                List<string> origLabels = orig.Select(r => r.label).OrderBy(l => l, StringComparer.Ordinal).ToList();
                List<string> onlyInCached = cachedLabels.Except(origLabels, StringComparer.Ordinal).ToList();
                List<string> onlyInOrig = origLabels.Except(cachedLabels, StringComparer.Ordinal).ToList();

                if (onlyInCached.Count > 0 || onlyInOrig.Count > 0)
                {
                    Debug.LogWarning(string.Format("[ResourceListCache] VERIFY LABEL DIFF {0}: only_in_cached=[{1}] only_in_orig=[{2}]",
                        _query,
                        string.Join(", ", onlyInCached),
                        string.Join(", ", onlyInOrig)));
                }
                else
                {
                    Debug.Log("[ResourceListCache] VERIFY OK " + _query);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ResourceListCache] VERIFY exception for " + _query + ": " + e.Message);
            }
        }
    }

    // ─── CachedWorkshopProvider ─────────────────────────────────────────────────

    /// <summary>
    /// Steam Workshop용 캐싱 프로바이더.
    /// 원본 Workshop{Prop,Environment,Character,Particle}ResourceProvider 를 교체한다.
    /// </summary>
    internal class CachedWorkshopProvider : IResourceProvider
    {
        public string ResourceProviderName => "STEAM_WORKSHOP";

        private readonly string _query;
        private readonly string _folder;
        private readonly Func<string, bool> _isSupportedFile;
        private readonly string _scheme;

        private readonly NameCache _cache;
        private readonly IResourceProvider _original;
        internal IResourceProvider Original => _original;
        internal NameCache Cache => _cache;
        private readonly Func<SteamWorkshop> _workshopGetter;
        // PruneAndSave 에 전달할 이 쿼리 전용 scope predicate.
        // 워크숍 설치 경로는 itemId 마다 다르므로, 폴더명("/props/")을 경로 구성요소로 포함하는지로 판별.
        // Props/Environments/Characters/Particles 는 서로 고유하므로 오탐 없음.
        private readonly Func<string, bool> _scopePredicate;

        // 3초 메모 캐시
        private List<Resource> _memo;
        private float _memoExpiry;

        // 동등성 검증 — 쿼리별 최초 1회만
        private bool _verified;

        public CachedWorkshopProvider(
            string query,
            string folder,
            Func<string, bool> isSupportedFile,
            string scheme,
            NameCache cache,
            IResourceProvider original,
            Func<SteamWorkshop> workshopGetter)
        {
            _query = query;
            _folder = folder;
            _isSupportedFile = isSupportedFile;
            _scheme = scheme;
            _cache = cache;
            _original = original;
            _workshopGetter = workshopGetter;
            string folderComponent = "/" + folder.ToLower() + "/";
            // StreamingAssets 루트(소문자 슬래시 정규화)를 미리 계산해 둔다.
            // 로컬 엔트리의 키는 이 prefix 로 시작하므로, 워크숍 predicate 에서 반드시 제외해야 한다.
            // 워크숍 설치 경로는 steamapps/workshop/content/... 이므로 이 prefix 와 겹치지 않는다.
            string streamingAssetsPrefix = Application.streamingAssetsPath.ToLower().Replace('\\', '/');
            _scopePredicate = key =>
                key.Contains(folderComponent, StringComparison.Ordinal) &&
                !key.StartsWith(streamingAssetsPrefix, StringComparison.Ordinal);
        }

        public List<Resource> ProvideResources(string query)
        {
            if (query != _query) return null;

            // 픽커가 열리는 순간 = 곧 썸네일 요청이 쏟아지는 순간. 늦게 등록된
            // 썸네일 리졸버(예: Steam 초기화 후의 Workshop용)도 여기서 반드시 래핑.
            ResourceListCachePlugin.BeforeListing();

            // Warudo 0.15's catalog is updated by FsNotify. Never hide a new
            // snapshot behind the old three-second fallback memo.
            if (ResourceListMemoryCache.TryGetWorkshop(query, out var snapshot))
            {
                if (!ReferenceEquals(_memo, snapshot))
                {
                    ResourceListCachePlugin.RecordSnapshot("WORKSHOP", query, snapshot.Count);
                    _memo = snapshot;
                    _memoExpiry = 0;
                }
                return snapshot;
            }
            return Scan(query);
        }

        private List<Resource> Scan(string query)
        {
            float now = Time.time;
            if (_memo != null && now < _memoExpiry)
            {
                return _memo;
            }

            var sw = SW.StartNew();
            bool warm = _memo != null;

            try
            {
                SteamWorkshop workshop = _workshopGetter();
                if (workshop == null)
                {
                    Debug.LogWarning("[ResourceListCache] SteamWorkshop is null for " + _query);
                    return _original.ProvideResources(query);
                }

                IEnumerable<WorkshopFileEntry> entries = workshop.GetFileEntries(_folder, "*.*", _isSupportedFile);

                List<string> activePaths = new List<string>();
                List<Resource> result = new List<Resource>();

                foreach (WorkshopFileEntry it in entries)
                {
                    string fullPath = workshop.GetFullPath(it.itemId, it.relativePath);
                    // GetFullPath returns null when GetItemInstallInfo fails (Steam offline / incomplete install).
                    // Guard: skip expensive name resolution and fall back to filename as label (convention).
                    string label;
                    if (fullPath != null)
                    {
                        label = _cache.GetOrResolve(fullPath, it.lastModifiedTime);
                        activePaths.Add(fullPath);
                    }
                    else
                    {
                        label = Path.GetFileName(it.relativePath);
                    }
                    result.Add(new Resource
                    {
                        label = label,
                        uri = new Uri(_scheme + "://workshop/" + it.itemId + "/" + it.relativePath)
                    });
                }

                // 워크숍은 UseFilenameForDuplicates 적용 안 함 (원본과 동일)
                _cache.PruneAndSave(activePaths, _scopePredicate);

                sw.Stop();
                Debug.Log(string.Format("[ResourceListCache] WORKSHOP {0}: {1} items, {2}ms ({3})",
                    _query, result.Count, sw.ElapsedMilliseconds, warm ? "warm" : "cold"));

                // 동등성 자가검증 (최초 1회)
                if (CacheSettings.VerifyAgainstOriginal && !_verified)
                {
                    _verified = true;
                    VerifyAgainstOriginalImpl(result);
                }

                _memo = result;
                _memoExpiry = now + 3f;
                return result;
            }
            catch (Exception e)
            {
                sw.Stop();
                Debug.LogError("[ResourceListCache] CachedWorkshopProvider error for " + _query + ": " + e);
                // 폴백: 원본 프로바이더에 위임
                try
                {
                    return _original.ProvideResources(query);
                }
                catch (Exception e2)
                {
                    Debug.LogError("[ResourceListCache] Workshop fallback also failed for " + _query + ": " + e2);
                    return null;
                }
            }
        }

        private void VerifyAgainstOriginalImpl(List<Resource> cached)
        {
            try
            {
                List<Resource> orig = _original.ProvideResources(_query);
                if (orig == null) orig = new List<Resource>();

                if (orig.Count != cached.Count)
                {
                    Debug.LogWarning(string.Format("[ResourceListCache] VERIFY MISMATCH {0}: cached={1} orig={2}",
                        _query, cached.Count, orig.Count));
                }

                List<string> cachedLabels = cached.Select(r => r.label).OrderBy(l => l, StringComparer.Ordinal).ToList();
                List<string> origLabels = orig.Select(r => r.label).OrderBy(l => l, StringComparer.Ordinal).ToList();
                List<string> onlyInCached = cachedLabels.Except(origLabels, StringComparer.Ordinal).ToList();
                List<string> onlyInOrig = origLabels.Except(cachedLabels, StringComparer.Ordinal).ToList();

                if (onlyInCached.Count > 0 || onlyInOrig.Count > 0)
                {
                    Debug.LogWarning(string.Format("[ResourceListCache] VERIFY LABEL DIFF {0}: only_in_cached=[{1}] only_in_orig=[{2}]",
                        _query,
                        string.Join(", ", onlyInCached),
                        string.Join(", ", onlyInOrig)));
                }
                else
                {
                    Debug.Log("[ResourceListCache] VERIFY OK " + _query);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ResourceListCache] VERIFY exception for " + _query + ": " + e.Message);
            }
        }
    }

    // ─── ProviderSwapper ────────────────────────────────────────────────────────

    /// <summary>
    /// ResourceManager.providers private 딕셔너리에 리플렉션으로 접근해
    /// 대상 8개 원본 프로바이더를 캐싱 구현체로 교체한다.
    /// </summary>
    internal static class ProviderSwapper
    {
        private static readonly HashSet<string> TargetProviderNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "PersistentDataDirectoryPropResourceProvider",
            "PersistentDataDirectoryEnvironmentResourceProvider",
            "PersistentDataDirectoryCharacterResourceProvider",
            "PersistentDataDirectoryParticleResourceProvider",
            "WorkshopPropResourceProvider",
            "WorkshopEnvironmentResourceProvider",
            "WorkshopCharacterResourceProvider",
            "WorkshopParticleResourceProvider",
        };

        /// <summary>
        /// 교체를 실행한다. 멱등: 이미 우리 타입이면 스킵.
        /// 리플렉션 실패 시 경고 로그만 남기고 교체하지 않는다.
        /// </summary>
        /// <returns>교체 성공한 원본 프로바이더 목록. 실패 시 null.</returns>
        public static List<IResourceProvider> SwapProviders(NameCache cache, Func<SteamWorkshop> workshopGetter)
        {
            try
            {
                // providers 필드 취득
                ResourceManager rm = Context.ResourceManager;
                FieldInfo fi = typeof(ResourceManager).GetField("providers",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi == null)
                {
                    Debug.LogWarning("[ResourceListCache] Cannot find 'providers' field on ResourceManager. No providers replaced.");
                    return null;
                }

                var providers = (Dictionary<string, List<IResourceProvider>>)fi.GetValue(rm);
                if (providers == null)
                {
                    Debug.LogWarning("[ResourceListCache] 'providers' field is null. No providers replaced.");
                    return null;
                }

                List<IResourceProvider> originals = new List<IResourceProvider>();
                int replaced = 0;

                foreach (KeyValuePair<string, List<IResourceProvider>> kv in providers)
                {
                    List<IResourceProvider> list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        IResourceProvider prov = list[i];
                        string typeName = prov.GetType().Name;

                        if (!TargetProviderNames.Contains(typeName)) continue;

                        // 멱등: 이미 우리 타입으로 교체됐으면 스킵
                        if (prov is CachedLocalProvider || prov is CachedWorkshopProvider)
                        {
                            Debug.Log("[ResourceListCache] " + typeName + " already replaced (idempotency). Skipping.");
                            continue;
                        }

                        IResourceProvider cached = CreateCached(prov, typeName, cache, workshopGetter);
                        if (cached == null) continue;

                        originals.Add(prov);
                        list[i] = cached;
                        replaced++;
                        Debug.Log("[ResourceListCache] Replaced " + typeName);
                    }
                }

                Debug.Log("[ResourceListCache] Provider swap complete: " + replaced + " providers replaced.");
                return originals;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ResourceListCache] ProviderSwapper failed: " + e);
                return null;
            }
        }

        private static IResourceProvider CreateCached(
            IResourceProvider original,
            string typeName,
            NameCache cache,
            Func<SteamWorkshop> workshopGetter)
        {
            switch (typeName)
            {
                case "PersistentDataDirectoryPropResourceProvider":
                    return new CachedLocalProvider(
                        query: "Prop",
                        folder: "Props",
                        pattern: "*.*",
                        predicate: it => it.ToLowerOptimized().EndsWith(".warudo"),
                        scheme: "prop",
                        cache: cache,
                        original: original);

                case "PersistentDataDirectoryEnvironmentResourceProvider":
                    return new CachedLocalProvider(
                        query: "Environment",
                        folder: "Environments",
                        pattern: "*.warudo",
                        predicate: null,
                        scheme: "environment",
                        cache: cache,
                        original: original);

                case "PersistentDataDirectoryCharacterResourceProvider":
                    return new CachedLocalProvider(
                        query: "Character",
                        folder: "Characters",
                        pattern: "*.*",
                        predicate: it => { string l = it.ToLowerOptimized(); return l.EndsWith(".vrm") || l.EndsWith(".warudo"); },
                        scheme: "character",
                        cache: cache,
                        original: original);

                case "PersistentDataDirectoryParticleResourceProvider":
                    return new CachedLocalProvider(
                        query: "Particle",
                        folder: "Particles",
                        pattern: "*.*",
                        predicate: it => it.ToLowerOptimized().EndsWith(".warudo"),
                        scheme: "particle",
                        cache: cache,
                        original: original);

                case "WorkshopPropResourceProvider":
                    return new CachedWorkshopProvider(
                        query: "Prop",
                        folder: "Props",
                        isSupportedFile: it => it.ToLowerOptimized().EndsWith(".warudo"),
                        scheme: "prop",
                        cache: cache,
                        original: original,
                        workshopGetter: workshopGetter);

                case "WorkshopEnvironmentResourceProvider":
                    return new CachedWorkshopProvider(
                        query: "Environment",
                        folder: "Environments",
                        isSupportedFile: it => it.ToLowerOptimized().EndsWith(".warudo"),
                        scheme: "environment",
                        cache: cache,
                        original: original,
                        workshopGetter: workshopGetter);

                case "WorkshopCharacterResourceProvider":
                    return new CachedWorkshopProvider(
                        query: "Character",
                        folder: "Characters",
                        isSupportedFile: it => { string l = it.ToLowerOptimized(); return l.EndsWith(".vrm") || l.EndsWith(".warudo"); },
                        scheme: "character",
                        cache: cache,
                        original: original,
                        workshopGetter: workshopGetter);

                case "WorkshopParticleResourceProvider":
                    return new CachedWorkshopProvider(
                        query: "Particle",
                        folder: "Particles",
                        isSupportedFile: it => it.ToLowerOptimized().EndsWith(".warudo"),
                        scheme: "particle",
                        cache: cache,
                        original: original,
                        workshopGetter: workshopGetter);

                default:
                    Debug.LogWarning("[ResourceListCache] Unknown target provider type: " + typeName);
                    return null;
            }
        }
    }

    // Only the ZIP's first, bounded modinfo.dat entry is read on workers.
    // No Unity, Steam or uMod objects may be touched here. Unknown layouts fall
    // back to the native resolver on the main thread. True + null means no icon.
    internal static class ModThumbnail
    {
        private const int Magic = 0x444F4D55; // UMOD
        private const int Limit = 16 * 1024 * 1024;

        public static bool TryRead(string path, out byte[] image)
        {
            image = null;
            try
            {
                using (var file = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                {
                    if (file.ReadInt32() != Magic) return false;
                    file.ReadInt64();
                    if (file.ReadUInt32() != 0x04034b50) return false;
                    file.ReadUInt16(); // ZIP version
                    if ((file.ReadUInt16() & 9) != 0) return false; // encrypted or deferred sizes
                    int method = file.ReadUInt16();
                    if (method != 0 && method != 8) return false;
                    file.ReadInt64(); // ZIP time and CRC
                    int packed = file.ReadInt32(), size = file.ReadInt32();
                    if (packed <= 0 || packed > Limit || size < 24 || size > Limit) return false;
                    if (file.ReadUInt16() != 11) return false;
                    int extra = file.ReadUInt16();
                    if (System.Text.Encoding.ASCII.GetString(file.ReadBytes(11)) != "modinfo.dat") return false;
                    file.BaseStream.Position += extra;
                    if (file.BaseStream.Length - file.BaseStream.Position < packed) return false;
                    byte[] data = file.ReadBytes(packed);
                    if (data.Length != packed) return false;
                    using (var source = new MemoryStream(data, false))
                    using (Stream input = method == 8 ? (Stream)new System.IO.Compression.DeflateStream(
                        source, System.IO.Compression.CompressionMode.Decompress) : source)
                    using (var reader = new BinaryReader(input))
                    {
                        if (reader.ReadInt32() != Magic) return false;
                        reader.ReadInt64(); // mod id
                        if (reader.ReadInt32() != 3) return false;
                        int flags = reader.ReadInt32();
                        if ((flags & ~7) != 0) return false;
                        if ((flags & 2) == 0) return true;
                        // The last field in v3 is a length-prefixed image. Accept
                        // only a complete, recognized image ending at the entry boundary.
                        byte[] body = reader.ReadBytes(size - 20);
                        if (body.Length != size - 20 || input.ReadByte() != -1) return false;
                        for (int i = 4; i <= body.Length - 12; i++)
                        {
                            if (BitConverter.ToInt32(body, i - 4) != body.Length - i) continue;
                            if (BitConverter.ToUInt32(body, i) == 0x53504238) // 8BPS
                                return TryPsdPreview(body, i, out image);
                            if (!IsImage(body, i)) continue;
                            image = new byte[body.Length - i];
                            Buffer.BlockCopy(body, i, image, 0, image.Length);
                            return true;
                        }
                        return false;
                    }
                }
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // Some exporters put a Photoshop document in the icon slot. Electron
        // can display the JPEG in its standard 0x040c thumbnail resource.
        private static bool TryPsdPreview(byte[] body, int start, out byte[] image)
        {
            image = null;
            for (int i = start + 26; i <= body.Length - 44; i++)
            {
                if (body[i] != '8' || body[i + 1] != 'B' || body[i + 2] != 'I' || body[i + 3] != 'M' ||
                    body[i + 4] != 4 || body[i + 5] != 12) continue;
                int header = i + 6 + ((body[i + 6] + 2) & ~1);
                if (header > body.Length - 36) return false;
                int size = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(body, header));
                if (size < 32 || size > body.Length - header - 4) return false;
                int jpeg = header + 32, bytes = size - 28;
                if (body[jpeg] != 255 || body[jpeg + 1] != 216 || body[jpeg + bytes - 2] != 255 || body[jpeg + bytes - 1] != 217)
                    return false;
                image = new byte[bytes];
                Buffer.BlockCopy(body, jpeg, image, 0, bytes);
                return true;
            }
            return false;
        }

        public static bool IsImage(byte[] b, int i = 0)
        {
            if (b == null || b.Length - i < 12) return false;
            uint tag = BitConverter.ToUInt32(b, i);
            return (tag == 0x474E5089 && BitConverter.ToUInt32(b, i + 4) == 0x0A1A0A0D) ||
                   (b[i] == 0xFF && b[i + 1] == 0xD8 && b[i + 2] == 0xFF) ||
                   (tag == 0x46464952 && BitConverter.ToUInt32(b, i + 8) == 0x50424557) ||
                   tag == 0x38464947;
        }
    }

    // ─── Plugin ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Warudo Prop/Environment/Character/Particle 소스 드롭다운 응답 속도 개선을 위한
    /// 리소스 목록 캐싱 플러그인.
    /// </summary>
    [PluginType(
        Id = "Moraecat.ResourceListCache",
        Name = "Resource List Cache",
        Description = "Warudo의 메모리 목록을 재사용하고 파일 미리보기를 병렬로 읽습니다. 내장 이미지가 없는 창작마당 항목은 Steam 대표 이미지를 캐시합니다.",
        Author = "moraecat",
        Version = "0.4.1",
        AssetTypes = new Type[] { },
        NodeTypes = new Type[] { })]
    public class ResourceListCachePlugin : Plugin
    {
        private NameCache _cache;
        private ResourceManager _resourceManager;
        private bool _destroyed;
        private static ResourceListCachePlugin _active;

        protected override void OnCreate()
        {
            base.OnCreate();
            _destroyed = false;
            _active = this;
            _lastWrapTime = -999f;
            _resourceManager = Context.ResourceManager;
            InitAsync().Forget();
            ThumbnailCacheDirectory = Path.Combine(Application.persistentDataPath, "moraecat_thumbnail_cache");
            WrapThumbnailResolvers();
            Task.Run(PruneThumbnailCache);
        }

        public override void OnUpdate()
        {
            base.OnUpdate();
            if (!_destroyed) WrapThumbnailResolvers();
        }

        protected override void OnDestroy()
        {
            // Stop pending initialization and calls from stale cached providers first.
            // OnUpdate replaces the old uncancellable periodic async loop.
            _destroyed = true;
            if (ReferenceEquals(_active, this)) _active = null;
            try
            {
                RestoreOwnedRegistrations();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ResourceListCache] Registration cleanup failed: " + e);
            }
            finally
            {
                GuardedThumbnailResolver.ClearCache();
                _cache = null;
                _resourceManager = null;
                base.OnDestroy();
            }
        }

        private void RestoreOwnedRegistrations()
        {
            if (_resourceManager == null) return;
            var thumbnailField = typeof(ResourceManager).GetField("uriThumbnailResolvers", BindingFlags.Instance | BindingFlags.NonPublic);
            var thumbnails = thumbnailField?.GetValue(_resourceManager) as Dictionary<string, List<IResourceUriThumbnailResolver>>;
            if (thumbnails != null)
            {
                foreach (var list in thumbnails.Values)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] is GuardedThumbnailResolver guard && ReferenceEquals(guard.Owner, this))
                            list[i] = guard.Inner;
                    }
                }
            }
            var providerField = typeof(ResourceManager).GetField("providers", BindingFlags.Instance | BindingFlags.NonPublic);
            var providers = providerField?.GetValue(_resourceManager) as Dictionary<string, List<IResourceProvider>>;
            if (providers == null) return;
            foreach (var list in providers.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is CachedLocalProvider local && ReferenceEquals(local.Cache, _cache))
                        list[i] = local.Original;
                    else if (list[i] is CachedWorkshopProvider workshop && ReferenceEquals(workshop.Cache, _cache))
                        list[i] = workshop.Original;
                }
            }
        }

        // One subscription lookup and one shared image per Workshop item. Covers are
        // only a fallback for installed items without a usable embedded image.
        private readonly Dictionary<ulong, Task<byte[]>> _covers = new Dictionary<ulong, Task<byte[]>>();
        private readonly System.Threading.SemaphoreSlim _downloads = new System.Threading.SemaphoreSlim(3);
        private Task<Dictionary<ulong, string>> _previews;
        private float _refreshPreviewsAfter;

        private Task<Dictionary<ulong, string>> PreviewUrls()
        {
            if (_previews == null || (_previews.IsCompleted && Time.realtimeSinceStartup >= _refreshPreviewsAfter))
            {
                _refreshPreviewsAfter = Time.realtimeSinceStartup + 600f;
                _previews = LoadPreviewUrls();
            }
            return _previews;
        }

        private async Task<Dictionary<ulong, string>> LoadPreviewUrls()
        {
            var urls = new Dictionary<ulong, string>();
            try
            {
                var workshop = Context.PluginManager.GetPlugin<CommunityPlugin>()?.SteamWorkshop;
                if (workshop != null)
                {
                    var items = await workshop.GetSubscribedItems();
                    if (_destroyed) return urls;
                    foreach (var item in items)
                    {
                        if (item.installed && IsSteamImage(item.previewImageUrl)) urls[item.id] = item.previewImageUrl;
                    }
                }
            }
            catch (Exception e)
            {
                if (!_destroyed) Debug.LogWarning("[ResourceListCache] Steam preview metadata unavailable: " + e.Message);
            }
            if (urls.Count == 0) _refreshPreviewsAfter = Time.realtimeSinceStartup + 20f;
            return urls;
        }

        internal static bool IsSteamImage(string value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme == "https"
                && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo)
                && (u.Host == "images.steamusercontent.com" || u.Host == "steamuserimages-a.akamaihd.net");
        }

        private async Task<byte[]> WorkshopCover(Uri uri)
        {
            string relative = uri.LocalPath.TrimStart('/');
            int slash = relative.IndexOf('/');
            if (uri.Authority != "workshop" || slash < 1 || !ulong.TryParse(relative.Substring(0, slash), out ulong id))
                return null;
            await UniTask.SwitchToMainThread();
            if (_destroyed) return null;
            if (_covers.TryGetValue(id, out var existing)) return await existing;
            var pending = FetchCover(id);
            _covers[id] = pending;
            try { return await pending; }
            finally { await UniTask.SwitchToMainThread(); _covers.Remove(id); }
        }

        private async Task<byte[]> FetchCover(ulong id)
        {
            string path = Path.Combine(ThumbnailCacheDirectory, "steam-" + id + ".thumb");
            byte[] stored = await Task.Run(() => GuardedThumbnailResolver.ReadCache(path));
            if (stored != null && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-7)) return stored;
            await UniTask.SwitchToMainThread();
            if (_destroyed) return null;
            Task<Dictionary<ulong, string>> pending = PreviewUrls();
            if (await Task.WhenAny(pending, Task.Delay(4500)) != pending) return stored;
            if (!(await pending).TryGetValue(id, out string url)) return stored;
            await _downloads.WaitAsync().ConfigureAwait(false);
            try
            {
                await UniTask.SwitchToMainThread();
                if (_destroyed) return null;
                using (var request = UnityEngine.Networking.UnityWebRequest.Get(url))
                {
                    request.timeout = 7;
                    request.redirectLimit = 0;
                    var operation = request.SendWebRequest();
                    while (!operation.isDone)
                    {
                        if (_destroyed || request.downloadedBytes > 8UL * 1024 * 1024)
                        {
                            request.Abort();
                            return stored;
                        }
                        await UniTask.Yield();
                    }
                    if (request.responseCode != 200 || request.downloadedBytes > 8UL * 1024 * 1024) return stored;
                    byte[] image = request.downloadHandler.data;
                    if (!ModThumbnail.IsImage(image)) return stored;
                    if (!_destroyed) await Task.Run(() => GuardedThumbnailResolver.WriteDiskCache(path, image));
                    return image;
                }
            }
            catch (Exception e)
            {
                if (!_destroyed) Debug.LogWarning("[ResourceListCache] Workshop cover " + id + ": " + e.Message);
                return stored;
            }
            finally { _downloads.Release(); }
        }

        // Unity, Steam and uMod calls stay on the player thread. Plain files can
        // be read concurrently without holding up unrelated entries in the picker.
        private class GuardedThumbnailResolver : IResourceUriThumbnailResolver
        {
            public IResourceUriThumbnailResolver Inner;
            public ResourceListCachePlugin Owner;

            private const long MemoryBudgetBytes = 32L * 1024 * 1024;
            private static readonly object CacheLock = new object();
            private static readonly Dictionary<string, byte[]> Cache = new Dictionary<string, byte[]>();
            private static readonly LinkedList<string> CacheOrder = new LinkedList<string>();
            private static readonly System.Threading.SemaphoreSlim MainThreadGate = new System.Threading.SemaphoreSlim(1, 1);
            private static readonly System.Threading.SemaphoreSlim FileGate = new System.Threading.SemaphoreSlim(3, 3);
            private static long _cacheBytes;
            // One resolver declining a URI must never suppress the others.
            private readonly Dictionary<string, DateTime> _retryAfter = new Dictionary<string, DateTime>();
            private readonly Dictionary<string, Task<byte[]>> _inFlight = new Dictionary<string, Task<byte[]>>();

            public static void ClearCache()
            {
                lock (CacheLock)
                {
                    Cache.Clear();
                    CacheOrder.Clear();
                    _cacheBytes = 0;
                }
            }

            private bool IsShuttingDown => Owner == null || Owner._destroyed;

            public async Task<byte[]> Resolve(Uri uri)
            {
                if (uri == null || IsShuttingDown) return null;
                bool local = Inner is CorePlugin.PersistentDataDirectoryGenericResourceUriThumbnailResolver;
                bool workshop = Inner is CommunityPlugin.WorkshopGenericResourceUriThumbnailResolver;
                if ((local && uri.Authority != "data") || (workshop && uri.Authority != "workshop")) return null;
                bool builtIn = local || workshop;
                // The native resolver does not support raw .anim files. In particular
                // don't queue them ahead of actual images or other plugins' resolvers.
                if (builtIn && uri.LocalPath.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) return null;

                await UniTask.SwitchToMainThread();
                if (IsShuttingDown) return null;
                string source = null;
                string key = uri.OriginalString;
                string diskPath = null;
                if (builtIn)
                {
                    try
                    {
                        source = ((CorePlugin.LocalGenericResourceUriThumbnailResolver)Inner).ResolveFilePath(uri);
                        if (string.IsNullOrEmpty(source)) return null;
                        var info = new FileInfo(source);
                        if (!info.Exists) return null;
                        // Invalidate memory, negative and disk entries together after a file update.
                        key = source.ToLowerInvariant().Replace('\\', '/') + "|" + info.LastWriteTimeUtc.Ticks + "|" + info.Length;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning("[ResourceListCache] Source lookup failed: " + e.Message);
                        return null;
                    }
                }

                Task<byte[]> task;
                lock (CacheLock)
                {
                    if (Cache.TryGetValue(key, out byte[] hit)) return hit;
                    if (_retryAfter.TryGetValue(key, out var until))
                    {
                        if (until > DateTime.UtcNow) return null;
                        _retryAfter.Remove(key);
                    }
                    if (!_inFlight.TryGetValue(key, out task))
                    {
                        if (source != null) diskPath = DiskCachePath(key);
                        task = ResolveUncached(uri, key, source, diskPath, workshop);
                        if (!task.IsCompleted) _inFlight[key] = task;
                    }
                }
                return await task.ConfigureAwait(false);
            }

            private async Task<byte[]> ResolveUncached(Uri uri, string key, string source, string diskPath, bool workshop)
            {
                try
                {
                    byte[] result = null;
                    bool resolved = false;
                    bool mod = source != null && source.EndsWith(".warudo", StringComparison.OrdinalIgnoreCase);
                    if (source != null)
                    {
                        await FileGate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            if (IsShuttingDown) return null;
                            await Task.Run(() =>
                            {
                                result = ReadCache(diskPath);
                                if (result != null) { resolved = true; return; }
                                if (!mod) return;
                                resolved = ModThumbnail.TryRead(source, out result);
                                if (resolved && result != null && !IsShuttingDown) WriteDiskCache(diskPath, result);
                            }).ConfigureAwait(false);
                        }
                        finally { FileGate.Release(); }
                    }

                    if (!resolved)
                    {
                        // Unknown formats retain the native parsing guard, including
                        // a frame boundary between potentially unsafe uMod operations.
                        result = await NativeResolve(uri, mod || source == null).ConfigureAwait(false);
                        if (result != null && !ModThumbnail.IsImage(result) && mod) result = null;
                        if (result != null && diskPath != null && !IsShuttingDown)
                            await Task.Run(() => WriteDiskCache(diskPath, result)).ConfigureAwait(false);
                    }
                    if (result == null && workshop && !IsShuttingDown)
                        result = await Owner.WorkshopCover(uri).ConfigureAwait(false);
                    if (IsShuttingDown) return null;
                    if (result != null && result.Length > 0) Remember(key, result);
                    else
                    {
                        lock (CacheLock)
                        {
                            if (_retryAfter.Count >= 4096) _retryAfter.Clear();
                            _retryAfter[key] = DateTime.UtcNow.AddSeconds(workshop ? 10 : 30);
                        }
                        return null;
                    }
                    return result;
                }
                catch (Exception e)
                {
                    if (!IsShuttingDown)
                        Debug.LogWarning("[ResourceListCache] Thumbnail resolve failed for " + uri + ": " + e.Message);
                    return null;
                }
                finally { lock (CacheLock) _inFlight.Remove(key); }
            }

            private async Task<byte[]> NativeResolve(Uri uri, bool serialize)
            {
                if (serialize) await MainThreadGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await UniTask.SwitchToMainThread();
                    if (IsShuttingDown) return null;
                    Task<byte[]> task = Inner.Resolve(uri);
                    byte[] result = task == null ? null : await task;
                    if (serialize && (result != null || Inner is CorePlugin.LocalGenericResourceUriThumbnailResolver))
                    {
                        await UniTask.SwitchToMainThread();
                        await UniTask.NextFrame();
                    }
                    return result;
                }
                finally { if (serialize) MainThreadGate.Release(); }
            }

            private static void Remember(string key, byte[] data)
            {
                if (data == null || data.LongLength > MemoryBudgetBytes) return;
                lock (CacheLock)
                {
                    if (Cache.TryGetValue(key, out byte[] old))
                    {
                        _cacheBytes -= old.LongLength;
                        CacheOrder.Remove(key);
                    }
                    Cache[key] = data;
                    CacheOrder.AddLast(key);
                    _cacheBytes += data.LongLength;
                    while (_cacheBytes > MemoryBudgetBytes && CacheOrder.First != null)
                    {
                        string oldest = CacheOrder.First.Value;
                        CacheOrder.RemoveFirst();
                        if (Cache.TryGetValue(oldest, out byte[] evicted))
                        {
                            _cacheBytes -= evicted.LongLength;
                            Cache.Remove(oldest);
                        }
                    }
                }
            }

            private static string DiskCachePath(string identity)
            {
                if (ThumbnailCacheDirectory == null) return null;
                using (var sha = System.Security.Cryptography.SHA1.Create())
                {
                    byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(identity));
                    return Path.Combine(ThumbnailCacheDirectory, BitConverter.ToString(hash).Replace("-", "") + ".thumb");
                }
            }

            public static byte[] ReadCache(string path)
            {
                try
                {
                    if (path == null || !File.Exists(path) || new FileInfo(path).Length > MemoryBudgetBytes) return null;
                    byte[] bytes = File.ReadAllBytes(path);
                    return ModThumbnail.IsImage(bytes) ? bytes : null;
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }

            public static void WriteDiskCache(string path, byte[] data)
            {
                if (path == null || data == null || data.LongLength > MemoryBudgetBytes) return;
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllBytes(temp, data);
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[ResourceListCache] Thumbnail disk cache write failed: " + e.Message);
                }
                finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } }
            }
        }

        // Captured on the main thread in OnCreate: Unity paths cannot be read from worker threads.
        internal static string ThumbnailCacheDirectory;

        // Drop thumbnails unused for 60 days and keep the folder under 300 MB.
        private static void PruneThumbnailCache()
        {
            try
            {
                if (ThumbnailCacheDirectory == null) return;
                var dir = new DirectoryInfo(ThumbnailCacheDirectory);
                if (!dir.Exists) return;
                var files = dir.GetFiles("*.thumb").OrderByDescending(f => f.LastAccessTimeUtc).ToList();
                long total = 0;
                DateTime cutoff = DateTime.UtcNow.AddDays(-60);
                int removed = 0;
                foreach (var file in files)
                {
                    total += file.Length;
                    if (file.LastAccessTimeUtc < cutoff || total > 300L * 1024 * 1024)
                    {
                        try { file.Delete(); removed++; } catch { }
                    }
                }
                foreach (var temp in dir.GetFiles("*.tmp")) { try { if (temp.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)) temp.Delete(); } catch { } }
                if (removed > 0) Debug.Log("[ResourceListCache] Pruned " + removed + " old thumbnail(s).");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ResourceListCache] Thumbnail cache prune failed: " + e.Message);
            }
        }

        private static bool IsThumbnailGuard(IResourceUriThumbnailResolver resolver)
        {
            return resolver != null && resolver.GetType().FullName == typeof(GuardedThumbnailResolver).FullName;
        }

        private static IResourceUriThumbnailResolver UnwrapThumbnailGuard(IResourceUriThumbnailResolver resolver)
        {
            var visited = new HashSet<IResourceUriThumbnailResolver>();
            while (IsThumbnailGuard(resolver))
            {
                if (!visited.Add(resolver)) throw new InvalidOperationException("Cyclic thumbnail guard chain");
                var inner = resolver.GetType().GetField("Inner", BindingFlags.Instance | BindingFlags.Public);
                resolver = inner?.GetValue(resolver) as IResourceUriThumbnailResolver;
                if (resolver == null) throw new InvalidOperationException("Thumbnail guard has no inner resolver");
            }
            return resolver;
        }

        internal static void BeforeListing()
        {
            if (_active != null && !_active._destroyed) WrapThumbnailResolvers();
        }

        internal static void RecordSnapshot(string source, string query, int count)
        {
            if (_active == null || _active._destroyed) return;
            if (source == "WORKSHOP" && count > 0) _active.PreviewUrls();
            Debug.Log("[ResourceListCache] " + source + " " + query + ": native catalog, " + count + " items");
        }

        private static float _lastWrapTime = -999f;

        internal static void WrapThumbnailResolvers()
        {
            if (_active == null || _active._destroyed) return;
            // 호출 폭주 방지 (픽커 쿼리마다 불리므로)
            if (Time.realtimeSinceStartup - _lastWrapTime < 1f)
            {
                return;
            }
            _lastWrapTime = Time.realtimeSinceStartup;
            try
            {
                ResourceManager rm = Context.ResourceManager;
                if (rm == null) return;
                _active._resourceManager = rm;
                FieldInfo field = typeof(ResourceManager).GetField("uriThumbnailResolvers", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field == null)
                {
                    Debug.LogError("[ResourceListCache] uriThumbnailResolvers field not found - Warudo version mismatch?");
                    return;
                }
                var dict = (Dictionary<string, List<IResourceUriThumbnailResolver>>)field.GetValue(rm);
                int wrapped = 0;
                foreach (List<IResourceUriThumbnailResolver> list in dict.Values)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        IResourceUriThumbnailResolver resolver = list[i];
                        if (IsThumbnailGuard(resolver))
                        {
                            var inner = resolver.GetType().GetField("Inner", BindingFlags.Instance | BindingFlags.Public)
                                ?.GetValue(resolver) as IResourceUriThumbnailResolver;
                            // One guard is sufficient, including one from another assembly.
                            if (inner != null && !IsThumbnailGuard(inner)) continue;
                            resolver = UnwrapThumbnailGuard(resolver);
                        }
                        Debug.Log("[ResourceListCache] Thumbnail resolver: " + resolver.GetType().FullName);
                        list[i] = new GuardedThumbnailResolver { Inner = resolver, Owner = _active };
                        wrapped++;
                    }
                }
                if (wrapped > 0)
                {
                    Debug.Log($"[ResourceListCache] Wrapped {wrapped} thumbnail resolver(s) - uMod parsing now main-thread only");
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[ResourceListCache] Thumbnail resolver wrap failed: " + e);
            }
        }

        private async UniTaskVoid InitAsync()
        {
            Debug.Log("[ResourceListCache] InitAsync started. Waiting for CommunityPlugin and providers...");

            const float TimeoutSeconds = 30f;
            float deadline = Time.realtimeSinceStartup + TimeoutSeconds;

            // CommunityPlugin 이 로드되고 SteamWorkshop 이 null 이 아닐 때까지 대기
            // 또한 providers 딕셔너리에 교체 대상 8종이 모두 등록될 때까지 대기
            while (true)
            {
                if (_destroyed) return;
                if (Time.realtimeSinceStartup > deadline)
                {
                    Debug.LogWarning("[ResourceListCache] Timed out waiting for CommunityPlugin/providers. No providers replaced.");
                    return;
                }

                CommunityPlugin community = Context.PluginManager.GetPlugin<CommunityPlugin>();
                if (community == null)
                {
                    await UniTask.Yield();
                    continue;
                }

                SteamWorkshop workshop = community.SteamWorkshop;
                if (workshop == null)
                {
                    await UniTask.Yield();
                    continue;
                }

                // providers 필드 체크
                if (!AreTargetProvidersRegistered())
                {
                    await UniTask.Yield();
                    continue;
                }

                // 모두 준비됨
                break;
            }

            Debug.Log("[ResourceListCache] All prerequisites ready. Initializing NameCache and swapping providers...");

            _cache = new NameCache();

            Func<SteamWorkshop> workshopGetter = () => Context.PluginManager.GetPlugin<CommunityPlugin>()?.SteamWorkshop;

            List<IResourceProvider> originals = ProviderSwapper.SwapProviders(_cache, workshopGetter);
            if (originals == null || originals.Count == 0)
            {
                Debug.LogWarning("[ResourceListCache] No providers were replaced.");
            }
            else
            {
                Debug.Log("[ResourceListCache] Plugin initialized. " + originals.Count + " providers replaced.");
            }
        }

        /// <summary>
        /// providers 딕셔너리에 교체 대상 8종이 모두 등록됐는지 확인한다.
        /// </summary>
        private bool AreTargetProvidersRegistered()
        {
            try
            {
                ResourceManager rm = Context.ResourceManager;
                FieldInfo fi = typeof(ResourceManager).GetField("providers",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi == null) return false;

                var providers = (Dictionary<string, List<IResourceProvider>>)fi.GetValue(rm);
                if (providers == null) return false;

                HashSet<string> found = new HashSet<string>(StringComparer.Ordinal);
                foreach (List<IResourceProvider> list in providers.Values)
                {
                    foreach (IResourceProvider p in list)
                    {
                        found.Add(p.GetType().Name);
                    }
                }

                HashSet<string> required = new HashSet<string>(StringComparer.Ordinal)
                {
                    "PersistentDataDirectoryPropResourceProvider",
                    "PersistentDataDirectoryEnvironmentResourceProvider",
                    "PersistentDataDirectoryCharacterResourceProvider",
                    "PersistentDataDirectoryParticleResourceProvider",
                    "WorkshopPropResourceProvider",
                    "WorkshopEnvironmentResourceProvider",
                    "WorkshopCharacterResourceProvider",
                    "WorkshopParticleResourceProvider",
                };

                return required.IsSubsetOf(found);
            }
            catch
            {
                return false;
            }
        }
    }
}
