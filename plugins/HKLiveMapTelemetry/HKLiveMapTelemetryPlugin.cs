using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace HKLiveMapTelemetry
{
    [BepInPlugin("com.hklivemap.telemetry", "HK Live Map Telemetry", "1.5.0")]
    public class HKLiveMapTelemetryPlugin : BaseUnityPlugin
    {
        private struct LocalRoomRect
        {
            public float cx, cy, w, h;
        }

        private const int UdpPort = 41937;
        private const int HttpPort = 41938;
        private const float TelemetryInterval = 0.10f;
        private const float LayoutInterval = 5.0f;
        private const float LiveProgressInterval = 0.50f;
        private const float LiveProgressHeartbeat = 8.0f;

        private string _gameId = "hk1";
        private UdpClient _udp;
        private IPEndPoint _udpTarget;
        private float _nextTelemetryTime;
        private float _nextLayoutTime;
        private float _nextProgressTime;
        private float _lastProgressPushTime;
        private int _lastProgressSig;
        private int _progressPushBusy;
        private string _lastScene = "";
        private int _lastProfileId = -1;
        private int _lastVisitedCount = -1;

        private Type _gmType;
        private Type _hcType;
        private Type _gameMapType;
        private Type _rmrType;
        private Type _sdType;
        private Type _pbiType;
        private Type _piiType;
        private Type _geoRockType;
        private MethodInfo _jsonToJsonMethod;
        private FieldInfo _rmrFullSpriteField;
        private bool _typesSearched;
        private bool _mapImageExported;
        private readonly Dictionary<string, LocalRoomRect> _roomCache =
            new Dictionary<string, LocalRoomRect>(StringComparer.OrdinalIgnoreCase);
        private bool _hasLastOutdoor;
        private float _lastOutdoorX, _lastOutdoorY;

        private void Awake()
        {
            string prod = (Application.productName ?? "") + " " + (Application.dataPath ?? "");
            _gameId = prod.IndexOf("silksong", StringComparison.OrdinalIgnoreCase) >= 0 ? "silksong" : "hk1";

            try
            {
                _udp = new UdpClient();
                _udpTarget = new IPEndPoint(IPAddress.Loopback, UdpPort);
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"UDP init failed: {ex.Message}");
            }

            Logger.LogInfo($"HKLiveMapTelemetry v1.5.0 loaded for game={_gameId}");
        }

        private void OnDestroy()
        {
            try { _udp?.Close(); } catch { }
        }

        private void EnsureTypes()
        {
            if (_typesSearched) return;
            _typesSearched = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = asm.GetName().Name;
                if (name == "UnityEngine.JSONSerializeModule" || name == "UnityEngine")
                {
                    Type ju = asm.GetType("UnityEngine.JsonUtility");
                    if (ju != null && _jsonToJsonMethod == null)
                    {
                        _jsonToJsonMethod = ju.GetMethod("ToJson", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(object) }, null);
                    }
                }
                if (name != "Assembly-CSharp") continue;
                _gmType = asm.GetType("GameManager");
                _hcType = asm.GetType("HeroController");
                _gameMapType = asm.GetType("GameMap");
                _rmrType = asm.GetType("RoughMapRoom");
                _sdType = asm.GetType("SceneData");
                _pbiType = asm.GetType("PersistentBoolItem");
                _piiType = asm.GetType("PersistentIntItem");
                _geoRockType = asm.GetType("GeoRock");
                if (_rmrType != null)
                {
                    _rmrFullSpriteField = _rmrType.GetField("fullSprite", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
            }
        }

        private Sprite GetBestRoomSprite(SpriteRenderer sr)
        {
            if (sr == null) return null;
            if (_rmrType != null && _rmrFullSpriteField != null)
            {
                try
                {
                    Component rmr = sr.gameObject.GetComponent(_rmrType);
                    if (rmr != null)
                    {
                        Sprite full = _rmrFullSpriteField.GetValue(rmr) as Sprite;
                        if (full != null) return full;
                    }
                }
                catch { }
            }
            return sr.sprite;
        }

        private static void ComputeLocalRoomBounds(Transform mapRoot, SpriteRenderer sr, Sprite targetSprite, out Vector2 center, out Vector2 size)
        {
            Transform tr = sr.transform;
            Bounds sb = targetSprite.bounds;
            Vector3 wMin = tr.TransformPoint(sb.min);
            Vector3 wMax = tr.TransformPoint(sb.max);
            Vector3 lMin = mapRoot.InverseTransformPoint(wMin);
            Vector3 lMax = mapRoot.InverseTransformPoint(wMax);
            center = new Vector2((lMin.x + lMax.x) * 0.5f, (lMin.y + lMax.y) * 0.5f);
            size = new Vector2(Mathf.Abs(lMax.x - lMin.x), Mathf.Abs(lMax.y - lMin.y));
        }

        private void Update()
        {
            float now = Time.unscaledTime;
            if (now < _nextTelemetryTime) return;
            _nextTelemetryTime = now + TelemetryInterval;

            try
            {
                EnsureTypes();
                object gm = GetStaticInstance(_gmType);
                object hc = GetStaticInstance(_hcType);
                object pd = gm != null ? GetMemberValue(gm, "playerData") : null;
                object gameMap = gm != null ? GetMemberValue(gm, "gameMap") : null;

                string sceneName = SceneManager.GetActiveScene().name ?? "";
                string gmScene = GetMemberValue(gm, "sceneName") as string;
                if (!string.IsNullOrEmpty(gmScene)) sceneName = gmScene;

                string mapZone = ReadMapZone(gm, pd);
                bool inGame = hc != null && !string.IsNullOrEmpty(sceneName) &&
                              !sceneName.Equals("Menu_Title", StringComparison.OrdinalIgnoreCase) &&
                              !sceneName.Equals("Opening_Sequence", StringComparison.OrdinalIgnoreCase);

                float hx = 0f, hy = 0f;
                bool facingRight = true;
                if (hc is Component hcComp && hcComp != null)
                {
                    Vector3 pos = hcComp.transform.position;
                    hx = pos.x;
                    hy = pos.y;
                    object cState = GetMemberValue(hc, "cState");
                    if (cState != null)
                    {
                        facingRight = ToBool(GetMemberValue(cState, "facingRight"), true);
                    }
                }

                float sceneW = ToFloat(GetMemberValue(gm, "sceneWidth"), 0f);
                float sceneH = ToFloat(GetMemberValue(gm, "sceneHeight"), 0f);

                int health = ToInt(GetMemberValue(pd, "health"));
                int maxHealth = ToInt(GetMemberValue(pd, "maxHealth"));
                int healthBlue = ToInt(GetMemberValue(pd, "healthBlue"));
                bool atBench = ToBool(GetMemberValue(pd, "atBench"), false);

                int mp = _gameId == "silksong"
                    ? ToInt(GetMemberValue(pd, "silk"))
                    : ToInt(GetMemberValue(pd, "MPCharge"));
                int mpMax = _gameId == "silksong"
                    ? ToInt(GetMemberValue(pd, "silkMax"), 9)
                    : ToInt(GetMemberValue(pd, "maxMP"), 99);
                int currency = _gameId == "silksong"
                    ? ToInt(GetMemberValue(pd, "rosaries"))
                    : ToInt(GetMemberValue(pd, "geo"));
                int shards = _gameId == "silksong"
                    ? ToInt(GetMemberValue(pd, "ShellShards"))
                    : 0;

                int visitedCount = 0;
                if (GetMemberValue(pd, "scenesVisited") is ICollection visitedCol)
                {
                    visitedCount = visitedCol.Count;
                }

                int profileId = ToInt(GetMemberValue(pd, "profileID"), 0);
                if (profileId <= 0) profileId = ToInt(GetMemberValue(gm, "profileID"), 0);
                float playTime = ToFloat(GetMemberValue(pd, "playTime"), 0f);

                bool slotChanged = profileId != _lastProfileId || (_lastVisitedCount > visitedCount + 3);
                if (slotChanged)
                {
                    _lastProfileId = profileId;
                }
                _lastVisitedCount = visitedCount;

                if (inGame && (slotChanged || sceneName != _lastScene || now >= _nextLayoutTime || _roomCache.Count == 0))
                {
                    _lastScene = sceneName;
                    _nextLayoutTime = now + LayoutInterval;
                    Transform mapRoot;
                    var validRenderers = ExportMapLayout(gameMap, pd, out mapRoot);
                    if (!_mapImageExported && mapRoot != null && validRenderers.Count > 0)
                    {
                        _mapImageExported = true;
                        RenderAndExportFullMap(mapRoot, validRenderers);
                    }
                }

                bool hasMapPos = false;
                bool nativeMapPos = false;
                float mapX = 0f, mapY = 0f;
                if (inGame && gameMap != null)
                {
                    if (_gameId == "hk1" && _roomCache.Count > 0)
                    {
                        bool inRoom = ToBool(GetMemberValue(gameMap, "inRoom"), false);
                        string targetScene = inRoom ? (GetMemberValue(gameMap, "doorScene") as string ?? sceneName) : sceneName;
                        float px = inRoom ? ToFloat(GetMemberValue(gameMap, "doorX"), hx) : hx;
                        float py = inRoom ? ToFloat(GetMemberValue(gameMap, "doorY"), hy) : hy;
                        float ox = inRoom ? ToFloat(GetMemberValue(gameMap, "doorOriginOffsetX"), 0f) : ToFloat(GetMemberValue(gameMap, "originOffsetX"), 0f);
                        float oy = inRoom ? ToFloat(GetMemberValue(gameMap, "doorOriginOffsetY"), 0f) : ToFloat(GetMemberValue(gameMap, "originOffsetY"), 0f);
                        float gsw = inRoom ? ToFloat(GetMemberValue(gameMap, "doorSceneWidth"), sceneW) : ToFloat(GetMemberValue(gameMap, "sceneWidth"), sceneW);
                        float gsh = inRoom ? ToFloat(GetMemberValue(gameMap, "doorSceneHeight"), sceneH) : ToFloat(GetMemberValue(gameMap, "sceneHeight"), sceneH);
                        if (gsw <= 0.01f) gsw = sceneW;
                        if (gsh <= 0.01f) gsh = sceneH;

                        LocalRoomRect rr;
                        if (!string.IsNullOrEmpty(targetScene) && _roomCache.TryGetValue(targetScene, out rr) && gsw > 0.01f && gsh > 0.01f)
                        {
                            float rx = Mathf.Clamp01((px + ox) / gsw);
                            float ry = Mathf.Clamp01((py + oy) / gsh);
                            mapX = rr.cx - rr.w * 0.5f + rx * rr.w;
                            mapY = rr.cy - rr.h * 0.5f + ry * rr.h;
                            hasMapPos = true;
                            nativeMapPos = true;
                            _hasLastOutdoor = true;
                            _lastOutdoorX = mapX;
                            _lastOutdoorY = mapY;
                        }
                        else if (_hasLastOutdoor)
                        {
                            mapX = _lastOutdoorX;
                            mapY = _lastOutdoorY;
                            hasMapPos = true;
                            nativeMapPos = true;
                        }
                    }

                    if (!hasMapPos)
                    {
                        if (_gameId == "silksong")
                        {
                            try
                            {
                                var m = gameMap.GetType().GetMethod("PositionCompassAndCorpse", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                                if (m != null) m.Invoke(gameMap, null);
                            }
                            catch { }
                        }
                        object compass = GetMemberValue(gameMap, "compassIcon") ?? GetMemberValue(gameMap, "CompassIcon");
                        Transform cTr = (compass as GameObject)?.transform ?? (compass as Component)?.transform;
                        if (cTr != null)
                        {
                            Vector3 p = cTr.localPosition;
                            if (Mathf.Abs(p.x) > 0.0001f || Mathf.Abs(p.y) > 0.0001f)
                            {
                                hasMapPos = true;
                                nativeMapPos = true;
                                mapX = p.x;
                                mapY = p.y;
                            }
                        }
                    }
                }

                var sb = new StringBuilder(420);
                sb.Append('{');
                AppendStr(sb, "game", _gameId); sb.Append(',');
                AppendLong(sb, "ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); sb.Append(',');
                AppendInt(sb, "profileId", profileId); sb.Append(',');
                AppendFloat(sb, "playTime", playTime); sb.Append(',');
                AppendBool(sb, "inGame", inGame); sb.Append(',');
                AppendStr(sb, "scene", sceneName); sb.Append(',');
                AppendStr(sb, "zone", mapZone); sb.Append(',');
                AppendFloat(sb, "x", hx); sb.Append(',');
                AppendFloat(sb, "y", hy); sb.Append(',');
                AppendBool(sb, "facingRight", facingRight); sb.Append(',');
                AppendFloat(sb, "sceneW", sceneW); sb.Append(',');
                AppendFloat(sb, "sceneH", sceneH); sb.Append(',');
                AppendBool(sb, "atBench", atBench); sb.Append(',');
                AppendInt(sb, "health", health); sb.Append(',');
                AppendInt(sb, "maxHealth", maxHealth); sb.Append(',');
                AppendInt(sb, "healthBlue", healthBlue); sb.Append(',');
                AppendInt(sb, "mp", mp); sb.Append(',');
                AppendInt(sb, "mpMax", mpMax); sb.Append(',');
                AppendInt(sb, "currency", currency); sb.Append(',');
                AppendInt(sb, "shards", shards); sb.Append(',');
                AppendInt(sb, "visitedCount", visitedCount); sb.Append(',');
                AppendBool(sb, "hasMapPos", hasMapPos); sb.Append(',');
                AppendBool(sb, "nativeMapPos", nativeMapPos); sb.Append(',');
                AppendFloat(sb, "mapX", mapX); sb.Append(',');
                AppendFloat(sb, "mapY", mapY);
                sb.Append('}');

                if (_udp != null)
                {
                    byte[] data = Encoding.UTF8.GetBytes(sb.ToString());
                    _udp.Send(data, data.Length, _udpTarget);
                }

                if (inGame && _gameId == "hk1" && pd != null && (slotChanged || now >= _nextProgressTime))
                {
                    _nextProgressTime = now + LiveProgressInterval;
                    TryExportLiveProgress(gm, pd, sceneName, profileId, playTime, slotChanged, now);
                }
            }
            catch
            {
                // Never disrupt gameplay
            }
        }

        private void TryExportLiveProgress(object gm, object pd, string activeScene, int profileId, float playTime, bool forcePush, float now)
        {
            if (_jsonToJsonMethod == null)
            {
                Type ju = Type.GetType("UnityEngine.JsonUtility, UnityEngine.JSONSerializeModule") ?? Type.GetType("UnityEngine.JsonUtility, UnityEngine");
                if (ju != null)
                {
                    _jsonToJsonMethod = ju.GetMethod("ToJson", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(object) }, null);
                }
                if (_jsonToJsonMethod == null) return;
            }

            object sd = GetMemberValue(gm, "sceneData") ?? GetStaticInstance(_sdType);
            if (sd == null) return;

            string pdJson = _jsonToJsonMethod.Invoke(null, new[] { pd }) as string;
            string sdJson = _jsonToJsonMethod.Invoke(null, new[] { sd }) as string;
            if (string.IsNullOrEmpty(pdJson) || string.IsNullOrEmpty(sdJson)) return;

            // Capture any active-scene PersistentBoolItem / GeoRock / PersistentIntItem states before room-exit SaveLevelState
            var activePbi = new List<KeyValuePair<string, string>>();
            if (_pbiType != null)
            {
                foreach (var obj in UnityEngine.Object.FindObjectsOfType(_pbiType))
                {
                    object d = GetMemberValue(obj, "persistentBoolData");
                    if (d != null && ToBool(GetMemberValue(d, "activated"), false))
                    {
                        string id = GetMemberValue(d, "id") as string;
                        string sc = GetMemberValue(d, "sceneName") as string;
                        if (string.IsNullOrEmpty(id) && obj is Component c1 && c1 != null) id = c1.gameObject.name;
                        if (string.IsNullOrEmpty(sc)) sc = activeScene;
                        if (!string.IsNullOrEmpty(sc) && !string.IsNullOrEmpty(id))
                        {
                            activePbi.Add(new KeyValuePair<string, string>(sc, id));
                        }
                    }
                }
            }

            var zeroRocks = new List<KeyValuePair<string, string>>();
            if (_geoRockType != null)
            {
                foreach (var obj in UnityEngine.Object.FindObjectsOfType(_geoRockType))
                {
                    object d = GetMemberValue(obj, "geoRockData");
                    if (d != null && ToInt(GetMemberValue(d, "hitsLeft"), 1) <= 0)
                    {
                        string id = GetMemberValue(d, "id") as string;
                        string sc = GetMemberValue(d, "sceneName") as string;
                        if (string.IsNullOrEmpty(id) && obj is Component c2 && c2 != null) id = c2.gameObject.name;
                        if (string.IsNullOrEmpty(sc)) sc = activeScene;
                        if (!string.IsNullOrEmpty(sc) && !string.IsNullOrEmpty(id))
                        {
                            zeroRocks.Add(new KeyValuePair<string, string>(sc, id));
                        }
                    }
                }
            }

            var zeroInts = new List<KeyValuePair<string, string>>();
            if (_piiType != null)
            {
                foreach (var obj in UnityEngine.Object.FindObjectsOfType(_piiType))
                {
                    object d = GetMemberValue(obj, "persistentIntData");
                    if (d != null && ToInt(GetMemberValue(d, "value"), 1) <= 0)
                    {
                        string id = GetMemberValue(d, "id") as string;
                        string sc = GetMemberValue(d, "sceneName") as string;
                        if (string.IsNullOrEmpty(id) && obj is Component c3 && c3 != null) id = c3.gameObject.name;
                        if (string.IsNullOrEmpty(sc)) sc = activeScene;
                        if (!string.IsNullOrEmpty(sc) && !string.IsNullOrEmpty(id))
                        {
                            zeroInts.Add(new KeyValuePair<string, string>(sc, id));
                        }
                    }
                }
            }

            unchecked
            {
                int sig = 17;
                sig = sig * 31 + profileId;
                sig = sig * 31 + pdJson.Length;
                sig = sig * 31 + pdJson.GetHashCode();
                sig = sig * 31 + sdJson.Length;
                sig = sig * 31 + sdJson.GetHashCode();
                sig = sig * 31 + activePbi.Count * 97 + zeroRocks.Count * 37 + zeroInts.Count * 13;
                foreach (var kv in activePbi) sig = sig * 31 + kv.Value.GetHashCode();
                foreach (var kv in zeroRocks) sig = sig * 31 + kv.Value.GetHashCode();
                foreach (var kv in zeroInts) sig = sig * 31 + kv.Value.GetHashCode();

                if (!forcePush && sig == _lastProgressSig && (now - _lastProgressPushTime) < LiveProgressHeartbeat)
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref _progressPushBusy, 1, 0) != 0)
                {
                    return;
                }
                _lastProgressSig = sig;
                _lastProgressPushTime = now;
            }

            var sb = new StringBuilder(pdJson.Length + sdJson.Length + 1024);
            sb.Append('{');
            AppendStr(sb, "game", _gameId); sb.Append(',');
            AppendInt(sb, "profileId", profileId); sb.Append(',');
            AppendFloat(sb, "playTime", playTime); sb.Append(',');
            AppendStr(sb, "scene", activeScene); sb.Append(',');
            AppendLong(sb, "ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); sb.Append(',');
            sb.Append("\"playerData\":").Append(pdJson).Append(',');
            sb.Append("\"sceneData\":").Append(sdJson).Append(',');
            sb.Append("\"liveActivePbi\":[");
            for (int i = 0; i < activePbi.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('['); WriteJsonString(sb, activePbi[i].Key); sb.Append(','); WriteJsonString(sb, activePbi[i].Value); sb.Append(']');
            }
            sb.Append("],\"liveZeroRocks\":[");
            for (int i = 0; i < zeroRocks.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('['); WriteJsonString(sb, zeroRocks[i].Key); sb.Append(','); WriteJsonString(sb, zeroRocks[i].Value); sb.Append(']');
            }
            sb.Append("],\"liveZeroInts\":[");
            for (int i = 0; i < zeroInts.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('['); WriteJsonString(sb, zeroInts[i].Key); sb.Append(','); WriteJsonString(sb, zeroInts[i].Value); sb.Append(']');
            }
            sb.Append("]}");

            string payload = sb.ToString();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    PostHttpAsync("/api/live-progress", payload);
                }
                finally
                {
                    Interlocked.Exchange(ref _progressPushBusy, 0);
                }
            });
        }

        private static bool IsJunkSprite(string rname, string zone, float w, float h)
        {
            if (string.IsNullOrEmpty(rname)) return true;
            if (w <= 0.05f || h <= 0.05f || w > 22f || h > 22f) return true;
            string[] badNames = {
                "pin", "icon", "text", "label", "compass", "backboard", "arrow",
                "vignette", "background", "border", "frame", "glow", "shadow", "mask", "cursor",
                "shade", "fader"
            };
            foreach (var b in badNames)
            {
                if (rname.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            string[] badZones = { "Next Area", "Sub Area", "Pins", "Compass", "UI", "Markers" };
            foreach (var bz in badZones)
            {
                if (!string.IsNullOrEmpty(zone) && zone.IndexOf(bz, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private List<KeyValuePair<string, SpriteRenderer>> ExportMapLayout(object gameMap, object pd, out Transform mapRoot)
        {
            var validList = new List<KeyValuePair<string, SpriteRenderer>>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (GetMemberValue(pd, "scenesVisited") is IEnumerable visitedEnum)
            {
                foreach (var item in visitedEnum)
                {
                    if (item is string s && !string.IsNullOrEmpty(s)) visited.Add(s);
                }
            }

            mapRoot = null;
            if (gameMap is Component gmComp && gmComp != null)
            {
                mapRoot = gmComp.transform;
            }
            else if (gameMap is GameObject gmGo && gmGo != null)
            {
                mapRoot = gmGo.transform;
            }
            else if (_gameMapType != null)
            {
                var found = UnityEngine.Object.FindObjectOfType(_gameMapType) as Component;
                if (found != null) mapRoot = found.transform;
            }

            var sb = new StringBuilder(24576);
            sb.Append('{');
            AppendStr(sb, "game", _gameId); sb.Append(',');
            AppendBool(sb, "localScaleFixed", true); sb.Append(',');
            AppendLong(sb, "ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); sb.Append(',');
            sb.Append("\"visited\":[");
            bool firstV = true;
            foreach (var v in visited)
            {
                if (!firstV) sb.Append(',');
                firstV = false;
                WriteJsonString(sb, v);
            }
            sb.Append("],\"rooms\":[");

            if (mapRoot != null)
            {
                var renderers = mapRoot.GetComponentsInChildren<SpriteRenderer>(true);
                bool firstR = true;
                var seenRooms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sr in renderers)
                {
                    if (sr == null) continue;
                    Sprite bestSprite = GetBestRoomSprite(sr);
                    if (bestSprite == null) continue;
                    GameObject go = sr.gameObject;
                    string rname = go.name ?? "";
                    string zone = go.transform.parent != null ? (go.transform.parent.name ?? "") : "";

                    Vector2 relCenter, localSize;
                    ComputeLocalRoomBounds(mapRoot, sr, bestSprite, out relCenter, out localSize);
                    if (IsJunkSprite(rname, zone, localSize.x, localSize.y)) continue;
                    if (!seenRooms.Add(rname)) continue;

                    _roomCache[rname] = new LocalRoomRect
                    {
                        cx = relCenter.x,
                        cy = relCenter.y,
                        w = localSize.x,
                        h = localSize.y
                    };

                    Color c = sr.color;
                    string hexColor = string.Format(
                        CultureInfo.InvariantCulture,
                        "#{0:X2}{1:X2}{2:X2}",
                        Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255),
                        Mathf.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255),
                        Mathf.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255));

                    bool isVisited = visited.Contains(rname);
                    if (!firstR) sb.Append(',');
                    firstR = false;
                    sb.Append('{');
                    AppendStr(sb, "scene", rname); sb.Append(',');
                    AppendStr(sb, "zone", zone); sb.Append(',');
                    AppendStr(sb, "color", hexColor); sb.Append(',');
                    AppendFloat(sb, "x", relCenter.x); sb.Append(',');
                    AppendFloat(sb, "y", relCenter.y); sb.Append(',');
                    AppendFloat(sb, "w", localSize.x); sb.Append(',');
                    AppendFloat(sb, "h", localSize.y); sb.Append(',');
                    AppendBool(sb, "visited", isVisited);
                    sb.Append('}');

                    validList.Add(new KeyValuePair<string, SpriteRenderer>(rname, sr));
                }
            }

            sb.Append("]}");
            string payload = sb.ToString();
            ThreadPool.QueueUserWorkItem(_ => PostHttpAsync("/api/map-layout", payload));
            return validList;
        }

        private void RenderAndExportFullMap(Transform mapRoot, List<KeyValuePair<string, SpriteRenderer>> items)
        {
            const int TempLayer = 31;
            var savedActive = new Dictionary<GameObject, bool>();
            var savedLayer = new Dictionary<GameObject, int>();
            var savedEnabled = new Dictionary<SpriteRenderer, bool>();
            var savedSprites = new Dictionary<SpriteRenderer, Sprite>();

            Action<GameObject> ensureActiveChain = (go) =>
            {
                Transform t = go.transform;
                while (t != null)
                {
                    if (!savedActive.ContainsKey(t.gameObject))
                    {
                        savedActive[t.gameObject] = t.gameObject.activeSelf;
                    }
                    if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                    if (t == mapRoot) break;
                    t = t.parent;
                }
            };

            GameObject camGo = null;
            RenderTexture rt = null;
            Texture2D tex = null;
            RenderTexture prevRt = RenderTexture.active;

            try
            {
                // Compute median center in mapRoot space to reject stray off-screen sprites (e.g. x=-186)
                var xs = new List<float>(items.Count);
                var ys = new List<float>(items.Count);
                foreach (var kv in items)
                {
                    if (kv.Value == null || kv.Value.sprite == null) continue;
                    Vector3 lc = mapRoot.InverseTransformPoint(kv.Value.transform.position);
                    xs.Add(lc.x);
                    ys.Add(lc.y);
                }
                xs.Sort(); ys.Sort();
                float medX = xs.Count > 0 ? xs[xs.Count / 2] : 0f;
                float medY = ys.Count > 0 ? ys[ys.Count / 2] : 0f;

                bool hasBounds = false;
                Bounds worldBounds = new Bounds();

                foreach (var kv in items)
                {
                    SpriteRenderer sr = kv.Value;
                    if (sr == null) continue;
                    Sprite bestSprite = GetBestRoomSprite(sr);
                    if (bestSprite == null) continue;
                    GameObject go = sr.gameObject;
                    Vector3 lc = mapRoot.InverseTransformPoint(go.transform.position);
                    if (Mathf.Abs(lc.x - medX) > 45f || Mathf.Abs(lc.y - medY) > 45f) continue;

                    ensureActiveChain(go);
                    if (!savedLayer.ContainsKey(go)) savedLayer[go] = go.layer;
                    if (!savedEnabled.ContainsKey(sr)) savedEnabled[sr] = sr.enabled;
                    if (sr.sprite != bestSprite && !savedSprites.ContainsKey(sr))
                    {
                        savedSprites[sr] = sr.sprite;
                        sr.sprite = bestSprite;
                    }
                    go.layer = TempLayer;
                    sr.enabled = true;

                    Bounds b = sr.bounds;
                    if (b.size.x > 0.001f && b.size.y > 0.001f)
                    {
                        if (!hasBounds) { worldBounds = b; hasBounds = true; }
                        else worldBounds.Encapsulate(b);
                    }
                }

                if (!hasBounds || worldBounds.size.x <= 0.1f || worldBounds.size.y <= 0.1f) return;

                float padX = worldBounds.size.x * 0.03f;
                float padY = worldBounds.size.y * 0.03f;
                float spanX = worldBounds.size.x + padX * 2f;
                float spanY = worldBounds.size.y + padY * 2f;
                float aspect = spanX / spanY;

                int texW = 6144;
                int texH = Mathf.Clamp(Mathf.RoundToInt(texW / aspect), 1024, 6144);
                texW = Mathf.Clamp(Mathf.RoundToInt(texH * aspect), 1024, 6144);

                rt = RenderTexture.GetTemporary(texW, texH, 16, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                camGo = new GameObject("HKLiveMapOffscreenCam");
                Camera cam = camGo.AddComponent<Camera>();
                cam.enabled = false;
                cam.orthographic = true;
                cam.orthographicSize = spanY / 2f;
                cam.aspect = (float)texW / texH;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                cam.cullingMask = 1 << TempLayer;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 100f;
                cam.transform.position = new Vector3(worldBounds.center.x, worldBounds.center.y, worldBounds.min.z - 15f);
                cam.transform.rotation = Quaternion.identity;
                cam.targetTexture = rt;
                cam.Render();

                RenderTexture.active = rt;
                tex = new Texture2D(texW, texH, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0, 0, texW, texH), 0, 0);
                tex.Apply();
                byte[] png = ImageConversion.EncodeToPNG(tex);

                Vector3 relMin = mapRoot.InverseTransformPoint(new Vector3(worldBounds.center.x - spanX / 2f, worldBounds.center.y - spanY / 2f, worldBounds.center.z));
                Vector3 relMax = mapRoot.InverseTransformPoint(new Vector3(worldBounds.center.x + spanX / 2f, worldBounds.center.y + spanY / 2f, worldBounds.center.z));

                var sb = new StringBuilder(png.Length * 2 + 256);
                sb.Append('{');
                AppendStr(sb, "game", _gameId); sb.Append(',');
                AppendFloat(sb, "minX", Mathf.Min(relMin.x, relMax.x)); sb.Append(',');
                AppendFloat(sb, "maxX", Mathf.Max(relMin.x, relMax.x)); sb.Append(',');
                AppendFloat(sb, "minY", Mathf.Min(relMin.y, relMax.y)); sb.Append(',');
                AppendFloat(sb, "maxY", Mathf.Max(relMin.y, relMax.y)); sb.Append(',');
                AppendStr(sb, "png", Convert.ToBase64String(png));
                sb.Append('}');

                string json = sb.ToString();
                ThreadPool.QueueUserWorkItem(_ => PostHttpAsync("/api/map-image", json));
                Logger.LogInfo($"HKLiveMapTelemetry rendered full map {texW}x{texH} ({png.Length} bytes) for {_gameId}");
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"RenderAndExportFullMap failed: {ex.Message}");
            }
            finally
            {
                RenderTexture.active = prevRt;
                if (tex != null) UnityEngine.Object.Destroy(tex);
                if (camGo != null) UnityEngine.Object.Destroy(camGo);
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                foreach (var kv in savedSprites) { if (kv.Key != null) kv.Key.sprite = kv.Value; }
                foreach (var kv in savedEnabled) { if (kv.Key != null) kv.Key.enabled = kv.Value; }
                foreach (var kv in savedLayer) { if (kv.Key != null) kv.Key.layer = kv.Value; }
                foreach (var kv in savedActive) { if (kv.Key != null) kv.Key.SetActive(kv.Value); }
            }
        }

        private static void PostHttpAsync(string path, string json)
        {
            try
            {
                byte[] body = Encoding.UTF8.GetBytes(json);
                string header =
                    "POST " + path + " HTTP/1.1\r\n" +
                    "Host: 127.0.0.1:" + HttpPort + "\r\n" +
                    "Content-Type: application/json\r\n" +
                    "Content-Length: " + body.Length + "\r\n" +
                    "Connection: close\r\n\r\n";
                byte[] headBytes = Encoding.ASCII.GetBytes(header);
                using (var client = new TcpClient())
                {
                    client.SendTimeout = 2000;
                    client.ReceiveTimeout = 2000;
                    client.Connect(IPAddress.Loopback, HttpPort);
                    using (var stream = client.GetStream())
                    {
                        stream.Write(headBytes, 0, headBytes.Length);
                        stream.Write(body, 0, body.Length);
                    }
                }
            }
            catch
            {
                // Companion app might not be open yet
            }
        }

        private static string ReadMapZone(object gm, object pd)
        {
            if (gm != null)
            {
                try
                {
                    var m = gm.GetType().GetMethod("GetCurrentMapZone", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (m != null)
                    {
                        object res = m.Invoke(gm, null);
                        if (res != null) return res.ToString();
                    }
                }
                catch { }
            }
            object z = GetMemberValue(pd, "mapZone");
            return z != null ? z.ToString() : "";
        }

        private static object GetStaticInstance(Type t)
        {
            if (t == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            try
            {
                var p = t.GetProperty("instance", flags) ?? t.GetProperty("Instance", flags);
                if (p != null) return p.GetValue(null, null);
                var f = t.GetField("instance", flags) ?? t.GetField("_instance", flags) ?? t.GetField("Instance", flags);
                if (f != null) return f.GetValue(null);
            }
            catch { }
            return null;
        }

        private static object GetMemberValue(object obj, string name)
        {
            if (obj == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type t = obj.GetType();
            try
            {
                var f = t.GetField(name, flags);
                if (f != null) return f.GetValue(obj);
                var p = t.GetProperty(name, flags);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj, null);
            }
            catch { }
            return null;
        }

        private static int ToInt(object o, int def = 0)
        {
            if (o == null) return def;
            try { return Convert.ToInt32(o, CultureInfo.InvariantCulture); } catch { return def; }
        }

        private static float ToFloat(object o, float def = 0f)
        {
            if (o == null) return def;
            try
            {
                float v = Convert.ToSingle(o, CultureInfo.InvariantCulture);
                return float.IsNaN(v) || float.IsInfinity(v) ? def : v;
            }
            catch { return def; }
        }

        private static bool ToBool(object o, bool def = false)
        {
            if (o == null) return def;
            try { return Convert.ToBoolean(o, CultureInfo.InvariantCulture); } catch { return def; }
        }

        private static void WriteJsonString(StringBuilder sb, string s)
        {
            sb.Append('"');
            if (s != null)
            {
                foreach (char c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                            else sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        private static void AppendStr(StringBuilder sb, string k, string v)
        {
            WriteJsonString(sb, k); sb.Append(':'); WriteJsonString(sb, v ?? "");
        }

        private static void AppendInt(StringBuilder sb, string k, int v)
        {
            WriteJsonString(sb, k); sb.Append(':').Append(v.ToString(CultureInfo.InvariantCulture));
        }

        private static void AppendLong(StringBuilder sb, string k, long v)
        {
            WriteJsonString(sb, k); sb.Append(':').Append(v.ToString(CultureInfo.InvariantCulture));
        }

        private static void AppendFloat(StringBuilder sb, string k, float v)
        {
            WriteJsonString(sb, k); sb.Append(':').Append(Math.Round(v, 3).ToString(CultureInfo.InvariantCulture));
        }

        private static void AppendBool(StringBuilder sb, string k, bool v)
        {
            WriteJsonString(sb, k); sb.Append(':').Append(v ? "true" : "false");
        }
    }
}
