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
    [BepInPlugin("com.hklivemap.telemetry", "HK Live Map Telemetry", "1.6.0")]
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
        private const float LiveProgressInterval = 0.20f;
        private const float LiveProgressHeartbeat = 8.0f;
        private const float RoomDetailCheckInterval = 0.75f;

        private string _gameId = "hk1";
        private UdpClient _udp;
        private IPEndPoint _udpTarget;
        private float _nextTelemetryTime;
        private float _nextLayoutTime;
        private float _nextProgressTime;
        private float _lastProgressPushTime;
        private int _lastProgressSig;
        private int _progressPushBusy;
        private float _nextRoomDetailTime;
        private string _lastRoomDetailScene = "";
        private int _lastRoomDetailSig;
        private int _roomDetailPushBusy;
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
        private Type _healthMgrType;
        private Type _damageHeroType;
        private Type _breakableType;
        private Type _transPointType;
        private Type _restBenchType;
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

            Logger.LogInfo($"HKLiveMapTelemetry v1.6.0 loaded for game={_gameId}");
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
                _healthMgrType = asm.GetType("HealthManager");
                _damageHeroType = asm.GetType("DamageHero");
                _breakableType = asm.GetType("Breakable");
                _transPointType = asm.GetType("TransitionPoint");
                _restBenchType = asm.GetType("RestBench");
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

                if (inGame && !string.IsNullOrEmpty(sceneName))
                {
                    if (!string.Equals(sceneName, _lastRoomDetailScene, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastRoomDetailScene = sceneName;
                        _lastRoomDetailSig = 0;
                        _nextRoomDetailTime = now + 0.22f;
                    }
                    else if (now >= _nextRoomDetailTime)
                    {
                        _nextRoomDetailTime = now + RoomDetailCheckInterval;
                        TryExportRoomDetail(sceneName, mapZone, sceneW, sceneH);
                    }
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
                foreach (var obj in Resources.FindObjectsOfTypeAll(_pbiType))
                {
                    if (!(obj is Component c1) || c1 == null || !c1.gameObject.scene.IsValid()) continue;
                    object d = GetMemberValue(obj, "persistentBoolData");
                    if (d != null && ToBool(GetMemberValue(d, "activated"), false))
                    {
                        string id = GetMemberValue(d, "id") as string;
                        string sc = GetMemberValue(d, "sceneName") as string;
                        if (string.IsNullOrEmpty(id)) id = c1.gameObject.name;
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
                foreach (var obj in Resources.FindObjectsOfTypeAll(_geoRockType))
                {
                    if (!(obj is Component c2) || c2 == null || !c2.gameObject.scene.IsValid()) continue;
                    object d = GetMemberValue(obj, "geoRockData");
                    if (d != null && ToInt(GetMemberValue(d, "hitsLeft"), 1) <= 0)
                    {
                        string id = GetMemberValue(d, "id") as string;
                        string sc = GetMemberValue(d, "sceneName") as string;
                        if (string.IsNullOrEmpty(id)) id = c2.gameObject.name;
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
                foreach (var obj in Resources.FindObjectsOfTypeAll(_piiType))
                {
                    if (!(obj is Component c3) || c3 == null || !c3.gameObject.scene.IsValid()) continue;
                    object d = GetMemberValue(obj, "persistentIntData");
                    if (d != null && ToInt(GetMemberValue(d, "value"), 1) <= 0)
                    {
                        string id = GetMemberValue(d, "id") as string;
                        string sc = GetMemberValue(d, "sceneName") as string;
                        if (string.IsNullOrEmpty(id)) id = c3.gameObject.name;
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

        private bool IsMonsterOrDynamicActor(GameObject go)
        {
            if (go == null) return true;
            int layer = go.layer;
            // Layer 9=Player, 11=Enemies, 12=Projectiles, 13=Hero Detector, 15=Enemy Attack, 16=Hero Attack, 20=Hero Box, 22=Enemy Detector, 26=Corpse
            if (layer == 5 || layer == 9 || layer == 11 || layer == 12 || layer == 13 || layer == 15 || layer == 16 || layer == 20 || layer == 22 || layer == 26)
            {
                return true;
            }
            string layerName = LayerMask.LayerToName(layer) ?? "";
            if (layerName.IndexOf("Enem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.IndexOf("Player", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.IndexOf("Hero", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.IndexOf("Project", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.IndexOf("Corpse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.IndexOf("Orbit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                layerName.Equals("UI", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            Transform tr = go.transform;
            int depth = 0;
            while (tr != null && depth < 8)
            {
                GameObject cur = tr.gameObject;
                if (_healthMgrType != null && cur.GetComponent(_healthMgrType) != null) return true;
                if (_hcType != null && cur.GetComponent(_hcType) != null) return true;
                int cl = cur.layer;
                if (cl == 9 || cl == 11 || cl == 12 || cl == 15 || cl == 16 || cl == 20 || cl == 26) return true;
                string nm = cur.name ?? "";
                if (nm.StartsWith("Knight", StringComparison.OrdinalIgnoreCase) ||
                    nm.StartsWith("Hero", StringComparison.OrdinalIgnoreCase) ||
                    nm.IndexOf("Hollow Shade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Enemy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Corpse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Climber", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Crawler", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Buzzer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Spitter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Shot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Glob", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nm.IndexOf("Bullet", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
                tr = tr.parent;
                depth++;
            }
            return false;
        }

        private static string GetHierarchyPathName(Transform tr)
        {
            if (tr == null) return "";
            string s = tr.name ?? "";
            if (tr.parent != null)
            {
                s = (tr.parent.name ?? "") + "/" + s;
                if (tr.parent.parent != null)
                {
                    s = (tr.parent.parent.name ?? "") + "/" + s;
                }
            }
            return s;
        }

        private static bool HasComponentInAncestors(GameObject go, Type compType)
        {
            if (go == null || compType == null) return false;
            Transform tr = go.transform;
            int depth = 0;
            while (tr != null && depth < 5)
            {
                if (tr.gameObject.GetComponent(compType) != null) return true;
                tr = tr.parent;
                depth++;
            }
            return false;
        }

        private static void AppendPolyJson(StringBuilder sb, List<Vector2> pts, string kind, string label, bool isEdge, ref bool first)
        {
            if (pts == null || pts.Count < (isEdge ? 2 : 3)) return;
            if (!first) sb.Append(',');
            first = false;
            sb.Append('{');
            if (!string.IsNullOrEmpty(kind)) { AppendStr(sb, "k", kind); sb.Append(','); }
            if (!string.IsNullOrEmpty(label)) { AppendStr(sb, "lbl", label); sb.Append(','); }
            if (isEdge) { AppendBool(sb, "edge", true); sb.Append(','); }
            sb.Append("\"pts\":[");
            for (int i = 0; i < pts.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[')
                  .Append(Math.Round(pts[i].x, 2).ToString(CultureInfo.InvariantCulture))
                  .Append(',')
                  .Append(Math.Round(pts[i].y, 2).ToString(CultureInfo.InvariantCulture))
                  .Append(']');
            }
            sb.Append("]}");
        }

        private static void ExtractColliderShapes(Collider2D col, List<List<Vector2>> outPolys, out bool isEdge)
        {
            isEdge = false;
            Transform tr = col.transform;
            Vector2 off = col.offset;

            if (col is BoxCollider2D box)
            {
                Vector2 half = box.size * 0.5f;
                if (half.x < 0.04f || half.y < 0.04f) return;
                var pts = new List<Vector2>(4)
                {
                    tr.TransformPoint(new Vector3(off.x - half.x, off.y - half.y, 0f)),
                    tr.TransformPoint(new Vector3(off.x + half.x, off.y - half.y, 0f)),
                    tr.TransformPoint(new Vector3(off.x + half.x, off.y + half.y, 0f)),
                    tr.TransformPoint(new Vector3(off.x - half.x, off.y + half.y, 0f))
                };
                outPolys.Add(pts);
                return;
            }

            if (col is PolygonCollider2D poly)
            {
                int pc = poly.pathCount;
                for (int p = 0; p < pc; p++)
                {
                    Vector2[] raw = poly.GetPath(p);
                    if (raw == null || raw.Length < 3) continue;
                    var pts = new List<Vector2>(raw.Length);
                    Vector2 prev = Vector2.zero;
                    for (int i = 0; i < raw.Length; i++)
                    {
                        Vector3 wp3 = tr.TransformPoint(new Vector3(raw[i].x + off.x, raw[i].y + off.y, 0f));
                        Vector2 wp = new Vector2(wp3.x, wp3.y);
                        if (pts.Count == 0 || (wp - prev).sqrMagnitude >= 0.0064f || i == raw.Length - 1)
                        {
                            pts.Add(wp);
                            prev = wp;
                        }
                    }
                    if (pts.Count >= 3) outPolys.Add(pts);
                }
                return;
            }

            if (col is EdgeCollider2D edge)
            {
                Vector2[] raw = edge.points;
                if (raw == null || raw.Length < 2) return;
                isEdge = true;
                var pts = new List<Vector2>(raw.Length);
                Vector2 prev = Vector2.zero;
                for (int i = 0; i < raw.Length; i++)
                {
                    Vector3 wp3 = tr.TransformPoint(new Vector3(raw[i].x + off.x, raw[i].y + off.y, 0f));
                    Vector2 wp = new Vector2(wp3.x, wp3.y);
                    if (pts.Count == 0 || (wp - prev).sqrMagnitude >= 0.0064f || i == raw.Length - 1)
                    {
                        pts.Add(wp);
                        prev = wp;
                    }
                }
                if (pts.Count >= 2) outPolys.Add(pts);
                return;
            }

            if (col is CompositeCollider2D comp)
            {
                int pc = comp.pathCount;
                for (int p = 0; p < pc; p++)
                {
                    int vc = comp.GetPathPointCount(p);
                    if (vc < 3) continue;
                    var buf = new Vector2[vc];
                    comp.GetPath(p, buf);
                    var pts = new List<Vector2>(vc);
                    Vector2 prev = Vector2.zero;
                    for (int i = 0; i < vc; i++)
                    {
                        Vector3 wp3 = tr.TransformPoint(new Vector3(buf[i].x, buf[i].y, 0f));
                        Vector2 wp = new Vector2(wp3.x, wp3.y);
                        if (pts.Count == 0 || (wp - prev).sqrMagnitude >= 0.0064f || i == vc - 1)
                        {
                            pts.Add(wp);
                            prev = wp;
                        }
                    }
                    if (pts.Count >= 3) outPolys.Add(pts);
                }
                return;
            }

            if (col is CircleCollider2D cir)
            {
                Vector3 c3 = tr.TransformPoint(new Vector3(off.x, off.y, 0f));
                Vector3 lossy = tr.lossyScale;
                float r = cir.radius * Mathf.Max(Mathf.Abs(lossy.x), Mathf.Abs(lossy.y));
                if (r < 0.1f) return;
                const int N = 12;
                var pts = new List<Vector2>(N);
                for (int i = 0; i < N; i++)
                {
                    float ang = (Mathf.PI * 2f * i) / N;
                    pts.Add(new Vector2(c3.x + Mathf.Cos(ang) * r, c3.y + Mathf.Sin(ang) * r));
                }
                outPolys.Add(pts);
                return;
            }

            Bounds b = col.bounds;
            if (b.size.x >= 0.1f && b.size.y >= 0.1f)
            {
                outPolys.Add(new List<Vector2>(4)
                {
                    new Vector2(b.min.x, b.min.y),
                    new Vector2(b.max.x, b.min.y),
                    new Vector2(b.max.x, b.max.y),
                    new Vector2(b.min.x, b.max.y)
                });
            }
        }

        private void TryExportRoomDetail(string activeScene, string mapZone, float sceneW, float sceneH)
        {
            var allCols = UnityEngine.Object.FindObjectsOfType<Collider2D>();
            if (allCols == null) return;

            // Compute fast structural signature so we only serialize & push when room or breakables/gates/items change
            int sig = 23;
            unchecked
            {
                sig = sig * 31 + activeScene.GetHashCode();
                sig = sig * 31 + Mathf.RoundToInt(sceneW * 10f);
                sig = sig * 31 + Mathf.RoundToInt(sceneH * 10f);
                int validColCnt = 0;
                for (int i = 0; i < allCols.Length; i++)
                {
                    Collider2D c = allCols[i];
                    if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                    Scene sc = c.gameObject.scene;
                    if (!sc.IsValid() || sc.name == "DontDestroyOnLoad") continue;
                    int l = c.gameObject.layer;
                    if (l == 9 || l == 11 || l == 12 || l == 15 || l == 16 || l == 20 || l == 26) continue;
                    validColCnt++;
                    sig = sig * 31 + c.GetInstanceID();
                }
                sig = sig * 31 + validColCnt;
            }

            if (sig == _lastRoomDetailSig) return;
            if (Interlocked.CompareExchange(ref _roomDetailPushBusy, 1, 0) != 0) return;
            _lastRoomDetailSig = sig;

            var sbTerrain = new StringBuilder(16384);
            var sbPlatforms = new StringBuilder(2048);
            var sbHazards = new StringBuilder(4096);
            var sbSecrets = new StringBuilder(2048);
            var sbGates = new StringBuilder(2048);
            bool fTer = true, fPlat = true, fHaz = true, fSec = true, fGate = true;

            float minX = 0f, minY = 0f;
            float maxX = sceneW > 1f ? sceneW : 40f;
            float maxY = sceneH > 1f ? sceneH : 30f;
            bool hasAnyBounds = sceneW > 1f && sceneH > 1f;

            var polyBuf = new List<List<Vector2>>(4);

            for (int i = 0; i < allCols.Length; i++)
            {
                Collider2D col = allCols[i];
                if (col == null || !col.enabled) continue;
                GameObject go = col.gameObject;
                if (!go.activeInHierarchy) continue;
                Scene sc = go.scene;
                if (!sc.IsValid() || sc.name == "DontDestroyOnLoad") continue;
                if (col is CompositeCollider2D) { }
                else if (col.usedByComposite) continue;

                if (IsMonsterOrDynamicActor(go)) continue;

                Bounds cb = col.bounds;
                if (cb.size.x < 0.08f && cb.size.y < 0.08f) continue;
                if (cb.size.x > 600f || cb.size.y > 600f) continue;

                int layer = go.layer;
                string layerName = LayerMask.LayerToName(layer) ?? "";
                string hName = GetHierarchyPathName(go.transform);
                bool isTerrainLayer = (layer == 8) ||
                                      layerName.Equals("Terrain", StringComparison.OrdinalIgnoreCase) ||
                                      layerName.Equals("Soft Terrain", StringComparison.OrdinalIgnoreCase);

                bool isHazard = HasComponentInAncestors(go, _damageHeroType) ||
                                layer == 17 ||
                                layerName.IndexOf("Hazard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Spike", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Thorn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Acid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("white_palace_saw", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Saw_Blade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Sawblade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Zap Bug", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Crusher", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isHazard)
                {
                    polyBuf.Clear();
                    bool isEdge;
                    ExtractColliderShapes(col, polyBuf, out isEdge);
                    string hKind = "spike";
                    if (hName.IndexOf("Acid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        hName.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0) hKind = "acid";
                    else if (hName.IndexOf("Saw", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             hName.IndexOf("Blade", StringComparison.OrdinalIgnoreCase) >= 0) hKind = "saw";
                    for (int p = 0; p < polyBuf.Count; p++)
                    {
                        AppendPolyJson(sbHazards, polyBuf[p], hKind, null, isEdge, ref fHaz);
                    }
                    continue;
                }

                // Secret breakable walls, quake floors & hidden dark masks
                bool hasBreakable = HasComponentInAncestors(go, _breakableType);
                bool isQuakeFloor = hName.IndexOf("Quake Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    hName.IndexOf("Quake_Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    hName.IndexOf("Break Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    hName.IndexOf("Glass Floor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    hName.IndexOf("Collapse Floor", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isBreakWall = hName.IndexOf("Breakable Wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   hName.IndexOf("Breakable_Wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   hName.IndexOf("Break Wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   hName.IndexOf("One Way Wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   hName.IndexOf("Fake Wall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   (hasBreakable && isTerrainLayer && Mathf.Max(cb.size.x, cb.size.y) >= 1.4f);
                bool isSecretCover = col.isTrigger &&
                                     Mathf.Max(cb.size.x, cb.size.y) >= 1.5f &&
                                     Mathf.Max(cb.size.x, cb.size.y) <= 55f &&
                                     (hName.IndexOf("Secret Mask", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      hName.IndexOf("Secret_Mask", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      hName.IndexOf("Tut_msk", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      hName.IndexOf("Walk_In_Cover", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      hName.IndexOf("Hidden Mask", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      hName.IndexOf("Darkness Region", StringComparison.OrdinalIgnoreCase) >= 0 && hName.IndexOf("Secret", StringComparison.OrdinalIgnoreCase) >= 0);

                if (isQuakeFloor || isBreakWall || isSecretCover)
                {
                    polyBuf.Clear();
                    bool isEdge;
                    ExtractColliderShapes(col, polyBuf, out isEdge);
                    string sKind = isQuakeFloor ? "quake_floor" : (isBreakWall ? "break_wall" : "secret_alcove");
                    string sLbl = isQuakeFloor ? "下砸脆地板" : (isBreakWall ? "隐藏可破墙" : "隐藏暗道");
                    for (int p = 0; p < polyBuf.Count; p++)
                    {
                        AppendPolyJson(sbSecrets, polyBuf[p], sKind, sLbl, isEdge, ref fSec);
                    }
                    continue;
                }

                // Gates, Shade Gates, Levers & Switches
                bool isShadeGate = hName.IndexOf("Shadow Gate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   hName.IndexOf("Shade Gate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   hName.IndexOf("Shadow_Gate", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isLever = (hName.IndexOf("Gate Switch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Toll Machine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Lever", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Ruins Lever", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                hName.IndexOf("Switch", StringComparison.OrdinalIgnoreCase) >= 0) &&
                               cb.size.x <= 5f && cb.size.y <= 5f &&
                               hName.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) < 0 &&
                               hName.IndexOf("Scene", StringComparison.OrdinalIgnoreCase) < 0;
                bool isGate = !col.isTrigger &&
                              (_transPointType == null || !HasComponentInAncestors(go, _transPointType)) &&
                              (hName.IndexOf("Gate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               hName.IndexOf("Iron Door", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               hName.IndexOf("Battle Door", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               hName.IndexOf("Toll Door", StringComparison.OrdinalIgnoreCase) >= 0) &&
                              Mathf.Max(cb.size.x, cb.size.y) >= 1.2f &&
                              Mathf.Max(cb.size.x, cb.size.y) <= 24f;

                if (isShadeGate || isLever || isGate)
                {
                    polyBuf.Clear();
                    bool isEdge;
                    ExtractColliderShapes(col, polyBuf, out isEdge);
                    string gKind = isShadeGate ? "shade_gate" : (isLever ? "lever" : "gate");
                    string gLbl = isShadeGate ? "暗影黑门" : (isLever ? (hName.IndexOf("Toll", StringComparison.OrdinalIgnoreCase) >= 0 ? "收费机" : "机关开关") : "铁闸门");
                    for (int p = 0; p < polyBuf.Count; p++)
                    {
                        AppendPolyJson(sbGates, polyBuf[p], gKind, gLbl, isEdge, ref fGate);
                    }
                    continue;
                }

                // Solid Terrain & One-Way Platforms
                if (!col.isTrigger && isTerrainLayer)
                {
                    if (!hasAnyBounds)
                    {
                        minX = cb.min.x; maxX = cb.max.x; minY = cb.min.y; maxY = cb.max.y;
                        hasAnyBounds = true;
                    }
                    else
                    {
                        if (cb.min.x < minX) minX = cb.min.x;
                        if (cb.max.x > maxX) maxX = cb.max.x;
                        if (cb.min.y < minY) minY = cb.min.y;
                        if (cb.max.y > maxY) maxY = cb.max.y;
                    }

                    bool isOneWay = col.usedByEffector ||
                                    go.GetComponent<PlatformEffector2D>() != null ||
                                    hName.IndexOf("One Way", StringComparison.OrdinalIgnoreCase) >= 0;
                    polyBuf.Clear();
                    bool isEdge;
                    ExtractColliderShapes(col, polyBuf, out isEdge);
                    for (int p = 0; p < polyBuf.Count; p++)
                    {
                        if (isOneWay) AppendPolyJson(sbPlatforms, polyBuf[p], null, null, isEdge, ref fPlat);
                        else AppendPolyJson(sbTerrain, polyBuf[p], null, null, isEdge, ref fTer);
                    }
                }
            }

            // Room Exits (TransitionPoint)
            var sbExits = new StringBuilder(1024);
            bool fExit = true;
            if (_transPointType != null)
            {
                foreach (var obj in UnityEngine.Object.FindObjectsOfType(_transPointType))
                {
                    if (!(obj is Component tp) || tp == null || !tp.gameObject.activeInHierarchy) continue;
                    Scene sc = tp.gameObject.scene;
                    if (!sc.IsValid() || sc.name == "DontDestroyOnLoad") continue;
                    string targetSc = GetMemberValue(tp, "targetScene") as string ?? "";
                    string entryPt = GetMemberValue(tp, "entryPoint") as string ?? "";
                    if (string.IsNullOrEmpty(targetSc)) continue;
                    Collider2D tc = tp.GetComponent<Collider2D>();
                    Vector3 pos = tp.transform.position;
                    float ex = pos.x, ey = pos.y, ew = 2.0f, eh = 3.0f;
                    if (tc != null)
                    {
                        Bounds tb = tc.bounds;
                        ex = tb.center.x; ey = tb.center.y;
                        ew = Mathf.Max(1.0f, tb.size.x);
                        eh = Mathf.Max(1.0f, tb.size.y);
                    }
                    if (!fExit) sbExits.Append(',');
                    fExit = false;
                    sbExits.Append('{');
                    AppendStr(sbExits, "door", tp.gameObject.name ?? ""); sbExits.Append(',');
                    AppendStr(sbExits, "target", targetSc); sbExits.Append(',');
                    AppendStr(sbExits, "entry", entryPt); sbExits.Append(',');
                    AppendFloat(sbExits, "x", ex); sbExits.Append(',');
                    AppendFloat(sbExits, "y", ey); sbExits.Append(',');
                    AppendFloat(sbExits, "w", ew); sbExits.Append(',');
                    AppendFloat(sbExits, "h", eh);
                    sbExits.Append('}');
                }
            }

            // Live In-Room Items & Facilities (Benches, Unbroken GeoRocks, Shiny Items, Grubs, Roots, Totems, Tablets)
            var sbItems = new StringBuilder(2048);
            bool fItem = true;
            var addedItemPos = new List<Vector2>();
            Action<string, string, float, float> addLiveItem = (kind, lbl, ix, iy) =>
            {
                Vector2 pt = new Vector2(ix, iy);
                for (int k = 0; k < addedItemPos.Count; k++)
                {
                    if ((addedItemPos[k] - pt).sqrMagnitude < 0.6f) return;
                }
                addedItemPos.Add(pt);
                if (!fItem) sbItems.Append(',');
                fItem = false;
                sbItems.Append('{');
                AppendStr(sbItems, "k", kind); sbItems.Append(',');
                AppendStr(sbItems, "lbl", lbl); sbItems.Append(',');
                AppendFloat(sbItems, "x", ix); sbItems.Append(',');
                AppendFloat(sbItems, "y", iy);
                sbItems.Append('}');
            };

            // 1) Benches
            foreach (var rpGo in GameObject.FindGameObjectsWithTag("RespawnPoint"))
            {
                if (rpGo == null || !rpGo.activeInHierarchy || !rpGo.scene.IsValid() || rpGo.scene.name == "DontDestroyOnLoad") continue;
                bool isBench = (_restBenchType != null && rpGo.GetComponent(_restBenchType) != null) ||
                               rpGo.name.IndexOf("Bench", StringComparison.OrdinalIgnoreCase) >= 0;
                if (isBench)
                {
                    Vector3 p = rpGo.transform.position;
                    addLiveItem("bench", "长椅", p.x, p.y);
                }
            }

            // 2) Active Unbroken GeoRocks
            if (_geoRockType != null)
            {
                foreach (var obj in UnityEngine.Object.FindObjectsOfType(_geoRockType))
                {
                    if (!(obj is Component c) || c == null || !c.gameObject.activeInHierarchy) continue;
                    if (!c.gameObject.scene.IsValid() || c.gameObject.scene.name == "DontDestroyOnLoad") continue;
                    object d = GetMemberValue(obj, "geoRockData");
                    int hits = d != null ? ToInt(GetMemberValue(d, "hitsLeft"), 1) : 1;
                    if (hits > 0)
                    {
                        Vector3 p = c.transform.position;
                        addLiveItem("geo_rock", "吉欧矿石", p.x, p.y);
                    }
                }
            }

            // 3) Active uncollected PersistentBoolItem landmarks (Shiny items, Grubs, Soul Totems, Chests, Roots)
            if (_pbiType != null)
            {
                foreach (var obj in UnityEngine.Object.FindObjectsOfType(_pbiType))
                {
                    if (!(obj is Component c) || c == null || !c.gameObject.activeInHierarchy) continue;
                    GameObject go = c.gameObject;
                    if (!go.scene.IsValid() || go.scene.name == "DontDestroyOnLoad") continue;
                    if (IsMonsterOrDynamicActor(go)) continue;
                    object d = GetMemberValue(obj, "persistentBoolData");
                    if (d != null && ToBool(GetMemberValue(d, "activated"), false)) continue;

                    string nm = GetHierarchyPathName(go.transform);
                    Vector3 p = go.transform.position;
                    if (nm.IndexOf("Shiny Item", StringComparison.OrdinalIgnoreCase) >= 0)
                        addLiveItem("shiny", "闪光收集品", p.x, p.y);
                    else if (nm.IndexOf("Grub Bottle", StringComparison.OrdinalIgnoreCase) >= 0 || nm.IndexOf("Grub_Bottle", StringComparison.OrdinalIgnoreCase) >= 0)
                        addLiveItem("grub", "幼虫瓶", p.x, p.y);
                    else if (nm.IndexOf("Dream Plant", StringComparison.OrdinalIgnoreCase) >= 0)
                        addLiveItem("root", "低语之根", p.x, p.y);
                    else if (nm.IndexOf("Chest", StringComparison.OrdinalIgnoreCase) >= 0 && nm.IndexOf("Geo", StringComparison.OrdinalIgnoreCase) >= 0)
                        addLiveItem("chest", "宝箱", p.x, p.y);
                    else if (nm.IndexOf("Cocoon", StringComparison.OrdinalIgnoreCase) >= 0 || nm.IndexOf("Blue Health", StringComparison.OrdinalIgnoreCase) >= 0)
                        addLiveItem("cocoon", "生命血茧", p.x, p.y);
                }
            }

            // 4) Active Soul Totems (PersistentIntItem)
            if (_piiType != null)
            {
                foreach (var obj in UnityEngine.Object.FindObjectsOfType(_piiType))
                {
                    if (!(obj is Component c) || c == null || !c.gameObject.activeInHierarchy) continue;
                    GameObject go = c.gameObject;
                    if (!go.scene.IsValid() || go.scene.name == "DontDestroyOnLoad") continue;
                    object d = GetMemberValue(obj, "persistentIntData");
                    if (d != null && ToInt(GetMemberValue(d, "value"), 1) <= 0) continue;
                    string nm = GetHierarchyPathName(go.transform);
                    if (nm.IndexOf("Soul Totem", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Vector3 p = go.transform.position;
                        addLiveItem("totem", "灵魂图腾", p.x, p.y);
                    }
                }
            }

            var sb = new StringBuilder(sbTerrain.Length + sbPlatforms.Length + sbHazards.Length + sbSecrets.Length + sbGates.Length + sbExits.Length + sbItems.Length + 512);
            sb.Append('{');
            AppendStr(sb, "game", _gameId); sb.Append(',');
            AppendStr(sb, "scene", activeScene); sb.Append(',');
            AppendStr(sb, "zone", mapZone); sb.Append(',');
            AppendFloat(sb, "sceneW", sceneW); sb.Append(',');
            AppendFloat(sb, "sceneH", sceneH); sb.Append(',');
            AppendFloat(sb, "minX", minX); sb.Append(',');
            AppendFloat(sb, "minY", minY); sb.Append(',');
            AppendFloat(sb, "maxX", Mathf.Max(maxX, minX + 5f)); sb.Append(',');
            AppendFloat(sb, "maxY", Mathf.Max(maxY, minY + 5f)); sb.Append(',');
            AppendLong(sb, "ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); sb.Append(',');
            sb.Append("\"terrain\":[").Append(sbTerrain).Append("],");
            sb.Append("\"platforms\":[").Append(sbPlatforms).Append("],");
            sb.Append("\"hazards\":[").Append(sbHazards).Append("],");
            sb.Append("\"secrets\":[").Append(sbSecrets).Append("],");
            sb.Append("\"gates\":[").Append(sbGates).Append("],");
            sb.Append("\"exits\":[").Append(sbExits).Append("],");
            sb.Append("\"items\":[").Append(sbItems).Append("]}");

            string payload = sb.ToString();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    PostHttpAsync("/api/room-detail", payload);
                }
                finally
                {
                    Interlocked.Exchange(ref _roomDetailPushBusy, 0);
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
