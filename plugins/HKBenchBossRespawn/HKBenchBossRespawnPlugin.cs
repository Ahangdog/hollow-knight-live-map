using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;

namespace HKBenchBossRespawn
{
    [BepInPlugin("com.hklivemap.benchwarp", "HK Position Anchor & Web Bench Warp", "2.3.0")]
    public class HKBenchBossRespawnPlugin : BaseUnityPlugin
    {
        internal const string AnchorMarkerName = "__HK_ANCHOR_WARP_MARKER__";
        private const int WebCmdUdpPort = 41940;

        internal static HKBenchBossRespawnPlugin Instance { get; private set; }

        private ConfigEntry<KeyCode> _saveAnchorKey;
        private ConfigEntry<KeyCode> _warpAnchorKey;

        private bool _hasAnchor;
        private int _lastAnchorHotkeyFrame = -1;
        private string _anchorScene = "";
        private Vector3 _anchorPos;

        private Harmony _harmony;
        private UdpClient _cmdUdp;
        private string _statusMessage = "";
        private float _statusClearTime;

        private bool _cjkChecked;
        private bool _useCjk;
        private Font _cjkFont;
        private GUIStyle _toastStyle;

        internal static bool IsBenchWarping;
        internal static bool PendingWarpRecovery;
        internal static bool PendingWarpIsBench;
        internal static string PendingWarpTargetScene = "";
        internal static Vector3? PendingAnchorTargetPos;
        private bool _recoveryCoroutineRunning;
        private float _warpTriggeredTime;

        internal sealed class PendingAnchorWarpInfo
        {
            public string TargetScene;
            public Vector3 TargetPosition;
            public string SavedRespawnScene;
            public string SavedRespawnMarker;
            public int SavedRespawnType;
            public MapZone SavedMapZone;
        }

        internal static PendingAnchorWarpInfo PendingAnchorWarp;
        internal static PendingAnchorWarpInfo DeferredBenchRestore;

        internal sealed class RecordedBench
        {
            public string SceneName;
            public string MarkerName;
            public int SpawnType;
            public int MapZoneInt;
        }

        private int _loadedSlot = -1;
        private readonly Dictionary<string, RecordedBench> _slotBenches =
            new Dictionary<string, RecordedBench>(StringComparer.OrdinalIgnoreCase);

        private void Awake()
        {
            Instance = this;

            _saveAnchorKey = Config.Bind("Anchor", "SaveAnchorKey", KeyCode.Keypad1, "Key to record current position (Numpad 1 / Alpha 1)");
            _warpAnchorKey = Config.Bind("Anchor", "WarpAnchorKey", KeyCode.Keypad2, "Key to teleport to recorded position (Numpad 2 / Alpha 2)");

            _harmony = Harmony.CreateAndPatchAll(typeof(HKWarpPatches), "com.hklivemap.benchwarp");
            try
            {
                _cmdUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, WebCmdUdpPort));
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Web bench warp UDP listener failed on 127.0.0.1:{WebCmdUdpPort}: {ex.Message}");
            }
            Logger.LogInfo("HK Position Anchor (1/2) & Web Bench Warp v2.3.0 loaded (F6 trainer removed).");
        }

        private void OnDestroy()
        {
            try { _cmdUdp?.Close(); } catch { }
            try { _harmony?.UnpatchSelf(); } catch { }
        }

        private void Update()
        {
            if ((_saveAnchorKey != null && Input.GetKeyDown(_saveAnchorKey.Value)) ||
                Input.GetKeyDown(KeyCode.Keypad1) ||
                Input.GetKeyDown(KeyCode.Alpha1))
            {
                TriggerSaveAnchorOnce();
            }
            if ((_warpAnchorKey != null && Input.GetKeyDown(_warpAnchorKey.Value)) ||
                Input.GetKeyDown(KeyCode.Keypad2) ||
                Input.GetKeyDown(KeyCode.Alpha2))
            {
                TriggerWarpAnchorOnce();
            }

            PollWebCommands();

            if (PendingWarpRecovery && !_recoveryCoroutineRunning)
            {
                GameManager gm = GameManager.instance;
                if (gm != null && !gm.IsInSceneTransition)
                {
                    bool sceneMatched = !string.IsNullOrEmpty(PendingWarpTargetScene) &&
                        string.Equals(gm.GetSceneNameString(), PendingWarpTargetScene, StringComparison.OrdinalIgnoreCase);
                    bool timedOut = (Time.unscaledTime - _warpTriggeredTime) > 4.0f;
                    if (sceneMatched || timedOut)
                    {
                        _recoveryCoroutineRunning = true;
                        StartCoroutine(RecoverAfterWarpCoroutine());
                    }
                }
            }
        }

        private void TriggerSaveAnchorOnce()
        {
            if (Time.frameCount == _lastAnchorHotkeyFrame) return;
            _lastAnchorHotkeyFrame = Time.frameCount;
            SaveCurrentAnchor();
        }

        private void TriggerWarpAnchorOnce()
        {
            if (Time.frameCount == _lastAnchorHotkeyFrame) return;
            _lastAnchorHotkeyFrame = Time.frameCount;
            WarpToAnchor();
        }

        private void SetStatus(string msg)
        {
            _statusMessage = msg;
            _statusClearTime = Time.unscaledTime + 2.4f;
        }

        private string T(string cn, string en) => _useCjk ? cn : en;

        private void SaveCurrentAnchor()
        {
            GameManager gm = GameManager.instance;
            HeroController hc = HeroController.instance;
            if (gm == null || hc == null || !gm.IsGameplayScene())
            {
                return;
            }
            _anchorScene = gm.GetSceneNameString();
            _anchorPos = hc.transform.position;
            _hasAnchor = true;
            Logger.LogInfo($"[Anchor] Saved position: {_anchorScene} ({_anchorPos.x:F2}, {_anchorPos.y:F2})");
            SetStatus(T($"已记录位置 ({_anchorScene})", $"Saved position ({_anchorScene})"));
        }

        private bool IsWarpBlocked(GameManager gm, HeroController hc, PlayerData pd, out string reason)
        {
            reason = "";
            if (gm == null || hc == null || pd == null)
            {
                reason = "null state";
                return true;
            }
            if (gm.IsInSceneTransition)
            {
                reason = "IsInSceneTransition";
                return true;
            }
            if (pd.health <= 0)
            {
                reason = $"health={pd.health}";
                return true;
            }
            if (hc.cState != null && (hc.cState.dead || hc.cState.hazardDeath || hc.cState.hazardRespawning || hc.cState.transitioning))
            {
                string flags =
                    (hc.cState.dead ? "dead," : "") +
                    (hc.cState.hazardDeath ? "hazardDeath," : "") +
                    (hc.cState.hazardRespawning ? "hazardRespawning," : "") +
                    (hc.cState.transitioning ? "transitioning," : "");
                if (gm.gameState == GameState.PLAYING ||
                    (gm.gameState == GameState.ENTERING_LEVEL && (Time.unscaledTime - _warpTriggeredTime) > 2.0f))
                {
                    Logger.LogInfo($"[Warp] Clearing stale cState flags while alive (hp={pd.health}, gs={gm.gameState}): {flags.TrimEnd(',')}");
                    ResetHeroCombatAndDashState(hc, clearInvulnerable: true);
                    if (gm.gameState == GameState.ENTERING_LEVEL)
                    {
                        gm.gameState = GameState.PLAYING;
                    }
                    return false;
                }
                reason = $"gameState={gm.gameState},flags={flags.TrimEnd(',')}";
                return true;
            }
            return false;
        }

        private void WarpToAnchor()
        {
            GameManager gm = GameManager.instance;
            HeroController hc = HeroController.instance;
            PlayerData pd = gm != null ? gm.playerData : PlayerData.instance;
            if (gm == null || hc == null || pd == null || !gm.IsGameplayScene())
            {
                return;
            }
            if (!_hasAnchor || string.IsNullOrEmpty(_anchorScene))
            {
                SetStatus(T("请先按 1 记录当前位置", "Press 1 to save position first"));
                return;
            }
            if (IsWarpBlocked(gm, hc, pd, out string blockReason))
            {
                Logger.LogInfo($"[Anchor] Warp blocked: {blockReason}");
                SetStatus(T("当前正在切图或死亡中，无法瞬移", "Cannot warp during transition/death"));
                return;
            }

            string cur = gm.GetSceneNameString();
            if (string.Equals(cur, _anchorScene, StringComparison.OrdinalIgnoreCase))
            {
                hc.transform.position = _anchorPos;
                var rb = hc.GetComponent<Rigidbody2D>();
                if (rb != null) rb.linearVelocity = Vector2.zero;
                Logger.LogInfo($"[Anchor] Same-scene warp: {_anchorScene} ({_anchorPos.x:F2}, {_anchorPos.y:F2})");
                SetStatus(T("已瞬移至记录点", "Warped to saved point"));
                return;
            }

            Logger.LogInfo($"[Anchor] Cross-scene warp: {cur} -> {_anchorScene} ({_anchorPos.x:F2}, {_anchorPos.y:F2})");
            PendingAnchorWarp = new PendingAnchorWarpInfo
            {
                TargetScene = _anchorScene,
                TargetPosition = _anchorPos,
                SavedRespawnScene = pd.respawnScene,
                SavedRespawnMarker = pd.respawnMarkerName,
                SavedRespawnType = pd.respawnType,
                SavedMapZone = pd.mapZone
            };

            IsBenchWarping = true;
            pd.atBench = false;
            pd.respawnScene = _anchorScene;
            pd.respawnMarkerName = AnchorMarkerName;
            pd.respawnType = 0;

            PendingAnchorTargetPos = _anchorPos;
            PendingWarpIsBench = false;
            SafeRespawnTransition(gm, _anchorScene);
        }

        private void PollWebCommands()
        {
            if (_cmdUdp == null) return;
            try
            {
                while (_cmdUdp.Available > 0)
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] raw = _cmdUdp.Receive(ref remote);
                    string cmdLine = Encoding.UTF8.GetString(raw).Trim();
                    string reply = HandleWebCommand(cmdLine);
                    if (!string.IsNullOrEmpty(reply))
                    {
                        byte[] outBytes = Encoding.UTF8.GetBytes(reply);
                        _cmdUdp.Send(outBytes, outBytes.Length, remote);
                    }
                }
            }
            catch
            {
                // Ignore transient UDP errors
            }
        }

        private string HandleWebCommand(string cmdLine)
        {
            if (string.IsNullOrEmpty(cmdLine)) return "ERR\tEmpty command";
            string[] parts = cmdLine.Split('\t');
            string op = parts[0];
            if (string.Equals(op, "PING", StringComparison.OrdinalIgnoreCase))
            {
                return "OK\tPONG";
            }
            if (string.Equals(op, "GEO", StringComparison.OrdinalIgnoreCase))
            {
                string mode = parts.Length > 1 ? parts[1] : "add";
                if (parts.Length < 3 || !int.TryParse(parts[2], out int amount))
                {
                    return "ERR\t无效的吉欧数值";
                }
                GameManager gm = GameManager.instance;
                HeroController hc = HeroController.instance;
                PlayerData pd = gm != null ? gm.playerData : PlayerData.instance;
                if (gm == null || hc == null || pd == null || !gm.IsGameplayScene())
                {
                    return "ERR\t当前不在游戏场景中（请先进入存档）";
                }
                int oldGeo = pd.geo;
                long targetLong = string.Equals(mode, "set", StringComparison.OrdinalIgnoreCase)
                    ? (long)amount
                    : (long)oldGeo + (long)amount;
                if (targetLong < 0) targetLong = 0;
                if (targetLong > int.MaxValue) targetLong = int.MaxValue;
                int targetGeo = (int)targetLong;
                int delta = targetGeo - oldGeo;
                if (delta > 0)
                {
                    hc.AddGeo(delta);
                }
                else if (delta < 0)
                {
                    hc.TakeGeo(-delta);
                }
                int newGeo = pd.geo;
                Logger.LogInfo($"[Geo] {mode} {amount}: {oldGeo} -> {newGeo}");
                SetStatus(T($"吉欧: {oldGeo} -> {newGeo}", $"Geo: {oldGeo} -> {newGeo}"));
                return $"OK\t{oldGeo}\t{newGeo}";
            }
            if (string.Equals(op, "WARP_BENCH", StringComparison.OrdinalIgnoreCase))
            {
                string benchId = parts.Length > 1 ? parts[1] : "";
                string scene = parts.Length > 2 ? parts[2] : "";
                BenchInfo target = null;
                if (!string.IsNullOrEmpty(benchId))
                {
                    foreach (BenchInfo b in BenchDatabase.AllBenches)
                    {
                        if (string.Equals(b.Id, benchId, StringComparison.OrdinalIgnoreCase))
                        {
                            target = b;
                            break;
                        }
                    }
                }
                if (target == null && !string.IsNullOrEmpty(scene))
                {
                    foreach (BenchInfo b in BenchDatabase.AllBenches)
                    {
                        if (string.Equals(b.SceneName, scene, StringComparison.OrdinalIgnoreCase))
                        {
                            target = b;
                            break;
                        }
                    }
                }
                if (target == null)
                {
                    return $"ERR\t未找到长椅 ({benchId}/{scene})";
                }
                if (TryWarpToBench(target, out string errMsg))
                {
                    return $"OK\t{target.AreaCn} · {target.NameCn}";
                }
                return $"ERR\t{errMsg}";
            }
            return "ERR\tUnknown command";
        }

        private bool TryWarpToBench(BenchInfo bench, out string errMsg)
        {
            errMsg = "";
            GameManager gm = GameManager.instance;
            HeroController hc = HeroController.instance;
            PlayerData pd = gm != null ? gm.playerData : PlayerData.instance;

            if (gm == null || hc == null || pd == null || !gm.IsGameplayScene())
            {
                errMsg = "当前不在游戏场景中（请先进入存档）";
                return false;
            }
            if (IsWarpBlocked(gm, hc, pd, out string blockReason))
            {
                Logger.LogInfo($"[Warp] Bench warp blocked: {blockReason}");
                errMsg = "正在切换场景或角色已死亡";
                return false;
            }

            EnsureSlotLoaded(pd);
            string marker = bench.DefaultMarker;
            int spawnType = 1;
            MapZone zone = bench.Zone;

            if (_slotBenches.TryGetValue(bench.SceneName, out RecordedBench rec))
            {
                if (!string.IsNullOrEmpty(rec.MarkerName)) marker = rec.MarkerName;
                spawnType = rec.SpawnType;
                if (rec.MapZoneInt > 0) zone = (MapZone)rec.MapZoneInt;
            }

            PendingAnchorWarp = null;
            PendingAnchorTargetPos = null;
            PendingWarpIsBench = true;
            IsBenchWarping = true;

            pd.atBench = false;
            pd.respawnScene = bench.SceneName;
            pd.respawnMarkerName = marker;
            pd.respawnType = spawnType;
            if (zone != MapZone.NONE) pd.mapZone = zone;

            try { gm.SaveGame(); } catch { }
            SetStatus(T($"传送至: {bench.AreaCn} · {bench.NameCn}", $"Warping: {bench.NameEn}"));
            SafeRespawnTransition(gm, bench.SceneName);
            return true;
        }

        private void SafeRespawnTransition(GameManager gm, string targetScene)
        {
            Time.timeScale = 1f;
            PlayerData pd = gm.playerData;
            if (pd != null)
            {
                pd.atBench = false;
                pd.disablePause = false;
                pd.isInvincible = false;
            }
            PendingWarpRecovery = true;
            PendingWarpTargetScene = targetScene;
            _recoveryCoroutineRunning = false;
            _warpTriggeredTime = Time.unscaledTime;
            gm.RespawningHero = true;
            gm.BeginSceneTransition(new GameManager.SceneLoadInfo
            {
                SceneName = targetScene,
                EntryGateName = "",
                EntryDelay = 0f,
                PreventCameraFadeOut = false,
                WaitForSceneTransitionCameraFade = true,
                Visualization = GameManager.SceneLoadVisualizations.Default,
                AlwaysUnloadUnusedAssets = true,
                IsFirstLevelForPlayer = false
            });
        }

        private void EnsureSlotLoaded(PlayerData pd)
        {
            if (pd == null) return;
            int slot = pd.profileID;
            if (slot <= 0) slot = 1;

            if (_loadedSlot == slot)
            {
                if (pd.scenesVisited != null && pd.scenesVisited.Count <= 2 && _slotBenches.Count > 1)
                {
                    _slotBenches.Clear();
                    try { File.Delete(GetSlotFilePath(slot)); } catch { }
                }
                return;
            }

            _loadedSlot = slot;
            _slotBenches.Clear();
            string path = GetSlotFilePath(slot);
            if (!File.Exists(path)) return;

            if (pd.scenesVisited != null && pd.scenesVisited.Count <= 2)
            {
                try { File.Delete(path); } catch { }
                return;
            }

            try
            {
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                    string[] parts = line.Split('\t');
                    if (parts.Length < 4) continue;
                    if (!int.TryParse(parts[2], out int st)) st = 1;
                    if (!int.TryParse(parts[3], out int mz)) mz = 0;
                    _slotBenches[parts[0]] = new RecordedBench
                    {
                        SceneName = parts[0],
                        MarkerName = parts[1],
                        SpawnType = st,
                        MapZoneInt = mz
                    };
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Failed to load slot benches: {ex.Message}");
            }
        }

        private string GetSlotFilePath(int slot)
        {
            return Path.Combine(Paths.ConfigPath, $"HKBenchBossRespawn_slot{slot}.tsv");
        }

        internal void RecordBench(string sceneName, string markerName, int spawnType, MapZone zone)
        {
            if (string.IsNullOrEmpty(sceneName)) return;
            PlayerData pd = PlayerData.instance;
            EnsureSlotLoaded(pd);

            string marker = string.IsNullOrEmpty(markerName) ? "RestBench" : markerName;
            _slotBenches[sceneName] = new RecordedBench
            {
                SceneName = sceneName,
                MarkerName = marker,
                SpawnType = spawnType,
                MapZoneInt = (int)zone
            };

            try
            {
                int slot = _loadedSlot > 0 ? _loadedSlot : 1;
                var sb = new StringBuilder();
                sb.AppendLine("# scene\tmarker\tspawnType\tmapZone");
                foreach (var kv in _slotBenches)
                {
                    var b = kv.Value;
                    sb.Append(b.SceneName).Append('\t')
                      .Append(b.MarkerName).Append('\t')
                      .Append(b.SpawnType).Append('\t')
                      .Append(b.MapZoneInt).AppendLine();
                }
                File.WriteAllText(GetSlotFilePath(slot), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Failed to save slot benches: {ex.Message}");
            }
        }

        private void EnsureGuiStyles()
        {
            if (!_cjkChecked)
            {
                _cjkChecked = true;
                try
                {
                    string[] installed = Font.GetOSInstalledFontNames();
                    string[] preferred =
                    {
                        "Noto Sans CJK SC",
                        "Noto Sans CJK TC",
                        "WenQuanYi Micro Hei",
                        "Microsoft YaHei",
                        "SimHei",
                        "Droid Sans Fallback"
                    };
                    foreach (string want in preferred)
                    {
                        foreach (string fontName in installed)
                        {
                            if (string.Equals(fontName, want, StringComparison.OrdinalIgnoreCase))
                            {
                                _cjkFont = Font.CreateDynamicFontFromOSFont(fontName, 14);
                                _useCjk = _cjkFont != null;
                                break;
                            }
                        }
                        if (_useCjk) break;
                    }
                }
                catch
                {
                    _useCjk = false;
                }
            }

            if (_toastStyle == null)
            {
                _toastStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 14
                };
                if (_useCjk && _cjkFont != null)
                {
                    _toastStyle.font = _cjkFont;
                }
            }
        }

        private void OnGUI()
        {
            GameManager gm = GameManager.instance;
            PlayerData pd = gm != null ? gm.playerData : null;
            if (gm == null || pd == null || !gm.IsGameplayScene()) return;

            EnsureGuiStyles();

            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown)
            {
                if ((_saveAnchorKey != null && ev.keyCode == _saveAnchorKey.Value) ||
                    ev.keyCode == KeyCode.Keypad1 ||
                    ev.keyCode == KeyCode.Alpha1 ||
                    ev.character == '1')
                {
                    TriggerSaveAnchorOnce();
                }
                else if ((_warpAnchorKey != null && ev.keyCode == _warpAnchorKey.Value) ||
                         ev.keyCode == KeyCode.Keypad2 ||
                         ev.keyCode == KeyCode.Alpha2 ||
                         ev.character == '2')
                {
                    TriggerWarpAnchorOnce();
                }
            }

            if (!string.IsNullOrEmpty(_statusMessage) && Time.unscaledTime < _statusClearTime)
            {
                GUI.Box(new Rect((Screen.width - 340f) * 0.5f, 20f, 340f, 32f), _statusMessage, _toastStyle);
            }
        }

        private IEnumerator RecoverAfterWarpCoroutine()
        {
            yield return null;
            if (PendingWarpIsBench)
            {
                yield return new WaitForSecondsRealtime(0.65f);
                HeroController hcBench = HeroController.instance;
                PlayerData pdBench = hcBench != null ? hcBench.playerData : PlayerData.instance;
                if (pdBench != null && pdBench.atBench)
                {
                    PendingWarpRecovery = false;
                    IsBenchWarping = false;
                    PendingWarpIsBench = false;
                    PendingWarpTargetScene = "";
                    ForceCameraFadeIn();
                    Logger.LogInfo("[Warp] Bench warp settled on bench; keeping native Resting state");
                }
                else
                {
                    CompleteWarpRecovery(hcBench);
                }
                _recoveryCoroutineRunning = false;
                yield break;
            }

            yield return new WaitForSecondsRealtime(0.25f);
            CompleteWarpRecovery(HeroController.instance);
            yield return new WaitForSecondsRealtime(0.30f);
            ResetHeroCombatAndDashState(HeroController.instance, clearInvulnerable: true);
            ForceCameraFadeIn();
            _recoveryCoroutineRunning = false;
        }

        internal static void ForceCameraFadeIn()
        {
            try
            {
                GameManager gm = GameManager.instance;
                if (gm != null)
                {
                    gm.cameraCtrl?.PositionToHero(false);
                    gm.FadeSceneIn();
                }
            }
            catch { }

            try
            {
                GameCameras gc = GameCameras.instance;
                if (gc != null)
                {
                    object fsm = null;
                    FieldInfo fi = gc.GetType().GetField("cameraFadeFSM", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (fi != null) fsm = fi.GetValue(gc);
                    if (fsm == null)
                    {
                        PropertyInfo pi = gc.GetType().GetProperty("cameraFadeFSM", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pi != null) fsm = pi.GetValue(gc, null);
                    }
                    if (fsm != null)
                    {
                        MethodInfo sendEv = fsm.GetType().GetMethod("SendEvent", new Type[] { typeof(string) });
                        sendEv?.Invoke(fsm, new object[] { "FADE SCENE IN" });
                    }
                }
            }
            catch { }
        }

        internal static void CompleteWarpRecovery(HeroController hc)
        {
            if (DeferredBenchRestore != null)
            {
                var def = DeferredBenchRestore;
                DeferredBenchRestore = null;
                try
                {
                    PlayerData pdRestore = hc != null ? hc.playerData : PlayerData.instance;
                    if (pdRestore != null)
                    {
                        pdRestore.respawnScene = def.SavedRespawnScene;
                        pdRestore.respawnMarkerName = def.SavedRespawnMarker;
                        pdRestore.respawnType = def.SavedRespawnType;
                        pdRestore.mapZone = def.SavedMapZone;
                    }
                }
                catch { }
            }

            if (PendingAnchorTargetPos.HasValue && hc != null)
            {
                try
                {
                    hc.transform.position = PendingAnchorTargetPos.Value;
                    var rbAnchor = hc.GetComponent<Rigidbody2D>();
                    if (rbAnchor != null) rbAnchor.linearVelocity = Vector2.zero;
                }
                catch { }
                PendingAnchorTargetPos = null;
            }

            if (!PendingWarpRecovery) return;

            PlayerData pdCheck = hc != null ? hc.playerData : PlayerData.instance;
            if (PendingWarpIsBench && pdCheck != null && pdCheck.atBench)
            {
                PendingWarpRecovery = false;
                IsBenchWarping = false;
                PendingWarpIsBench = false;
                PendingWarpTargetScene = "";
                ForceCameraFadeIn();
                Instance?.Logger.LogInfo("[Warp] Bench warp settled on bench; skipped forced stand-up");
                return;
            }

            PendingWarpRecovery = false;
            IsBenchWarping = false;
            PendingWarpIsBench = false;
            PendingWarpTargetScene = "";

            try { Time.timeScale = 1f; } catch { }

            GameManager gm = GameManager.instance;
            if (gm != null)
            {
                try { gm.RespawningHero = false; } catch { }
            }

            if (hc != null)
            {
                try
                {
                    var mr = hc.GetComponent<MeshRenderer>();
                    if (mr != null) mr.enabled = true;
                    var rb = hc.GetComponent<Rigidbody2D>();
                    if (rb != null) rb.bodyType = RigidbodyType2D.Dynamic;
                    hc.AffectedByGravity(true);
                    hc.transitionState = HeroTransitionState.WAITING_TO_TRANSITION;
                    ResetHeroCombatAndDashState(hc, clearInvulnerable: true);
                    hc.AcceptInput();
                    hc.RegainControl();
                    PlayerData pd = hc.playerData != null ? hc.playerData : PlayerData.instance;
                    if (pd != null)
                    {
                        pd.isInvincible = false;
                        pd.disablePause = false;
                        pd.atBench = false;
                    }
                }
                catch { }
            }

            ForceCameraFadeIn();
            Instance?.Logger.LogInfo("[Warp] Recovery & FadeSceneIn complete");
        }

        internal void LogInfo(string msg) => Logger.LogInfo(msg);

        internal static void ResetHeroCombatAndDashState(HeroController hc, bool clearInvulnerable)
        {
            if (hc == null) return;
            PlayerData pd = hc.playerData != null ? hc.playerData : PlayerData.instance;
            try
            {
                if (hc.cState != null)
                {
                    hc.cState.transitioning = false;
                    hc.cState.dead = false;
                    hc.cState.hazardDeath = false;
                    hc.cState.hazardRespawning = false;
                    hc.cState.recoiling = false;
                    hc.cState.recoilFrozen = false;
                    hc.cState.dashing = false;
                    hc.cState.backDashing = false;
                    hc.cState.casting = false;
                    hc.cState.castRecoiling = false;
                    hc.cState.focusing = false;
                    hc.cState.spellQuake = false;
                    hc.cState.superDashing = false;
                    hc.cState.superDashOnWall = false;
                    hc.cState.attacking = false;
                    hc.cState.nailCharging = false;
                    hc.cState.preventBackDash = false;
                    hc.cState.bouncing = false;
                    hc.cState.shroomBouncing = false;
                    hc.cState.swimming = false;
                    if (pd == null || !pd.atBench)
                    {
                        hc.cState.nearBench = false;
                    }
                    if (clearInvulnerable)
                    {
                        hc.cState.invulnerable = false;
                    }
                }
            }
            catch { }

            try
            {
                hc.damageMode = DamageMode.FULL_DAMAGE;
            }
            catch { }

            try
            {
                Transform hb = hc.transform.Find("HeroBox");
                if (hb != null && !hb.gameObject.activeSelf)
                {
                    hb.gameObject.SetActive(true);
                }
            }
            catch { }

            ResetHeroFsmToInactive(hc, "spellControl", "Spell Control");
            ResetHeroFsmToInactive(hc, "superDash", "Superdash");
            ResetHeroFsmToInactive(hc, "dreamNail", "Dream Nail");
            ResetHeroFsmToInactive(hc, null, "Nail Arts");

            try
            {
                GameManager gm = GameManager.instance;
                if (gm != null && !gm.IsInSceneTransition && gm.gameState == GameState.ENTERING_LEVEL)
                {
                    gm.gameState = GameState.PLAYING;
                }
            }
            catch { }
        }

        private static void ResetHeroFsmToInactive(HeroController hc, string fieldName, string fsmName)
        {
            if (hc == null) return;
            try
            {
                object fsm = null;
                if (!string.IsNullOrEmpty(fieldName))
                {
                    FieldInfo fi = hc.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (fi != null) fsm = fi.GetValue(hc);
                    if (fsm == null)
                    {
                        PropertyInfo pi = hc.GetType().GetProperty(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pi != null) fsm = pi.GetValue(hc, null);
                    }
                }
                if (fsm == null && !string.IsNullOrEmpty(fsmName))
                {
                    fsm = FSMUtility.LocateFSM(hc.gameObject, fsmName);
                }
                if (fsm == null) return;

                if (fsm is Behaviour beh && !beh.enabled)
                {
                    beh.enabled = true;
                }

                PropertyInfo stateProp = fsm.GetType().GetProperty("ActiveStateName", BindingFlags.Instance | BindingFlags.Public);
                string stateName = stateProp != null ? stateProp.GetValue(fsm, null) as string : null;
                if (!string.IsNullOrEmpty(stateName) && !string.Equals(stateName, "Inactive", StringComparison.OrdinalIgnoreCase))
                {
                    MethodInfo sendEv = fsm.GetType().GetMethod("SendEvent", new Type[] { typeof(string) });
                    sendEv?.Invoke(fsm, new object[] { "FSM CANCEL" });

                    string afterCancel = stateProp != null ? stateProp.GetValue(fsm, null) as string : null;
                    if (!string.IsNullOrEmpty(afterCancel) && !string.Equals(afterCancel, "Inactive", StringComparison.OrdinalIgnoreCase))
                    {
                        MethodInfo setState = fsm.GetType().GetMethod("SetState", new Type[] { typeof(string) });
                        setState?.Invoke(fsm, new object[] { "Inactive" });
                    }
                }
            }
            catch { }
        }
    }

    internal static class HKWarpPatches
    {
        [HarmonyPatch(typeof(HeroController), "FinishedEnteringScene")]
        [HarmonyPostfix]
        private static void FinishedEnteringScene_Postfix(HeroController __instance)
        {
            HKBenchBossRespawnPlugin.CompleteWarpRecovery(__instance);
            PlayerData pd = __instance != null ? (__instance.playerData ?? PlayerData.instance) : PlayerData.instance;
            bool isAlive = (pd == null || pd.health > 0);
            if (__instance != null && __instance.cState != null && isAlive &&
                (__instance.cState.dead || __instance.cState.hazardDeath || __instance.cState.hazardRespawning ||
                 __instance.cState.transitioning || __instance.damageMode == DamageMode.NO_DAMAGE))
            {
                HKBenchBossRespawnPlugin.ResetHeroCombatAndDashState(__instance, clearInvulnerable: true);
                HKBenchBossRespawnPlugin.Instance?.LogInfo("[Warp] Cleared stuck respawn state");
            }
        }

        [HarmonyPatch(typeof(HeroController), "LocateSpawnPoint")]
        [HarmonyPrefix]
        private static bool LocateSpawnPoint_Prefix(HeroController __instance, ref Transform __result)
        {
            PlayerData pd = __instance != null ? __instance.playerData : PlayerData.instance;
            var pending = HKBenchBossRespawnPlugin.PendingAnchorWarp;
            if (pd == null || pending == null) return true;
            if (!string.Equals(pd.respawnMarkerName, HKBenchBossRespawnPlugin.AnchorMarkerName, StringComparison.Ordinal)) return true;

            GameObject markerObj = new GameObject(HKBenchBossRespawnPlugin.AnchorMarkerName);
            markerObj.tag = "RespawnPoint";
            markerObj.transform.position = pending.TargetPosition;
            RespawnMarker rm = markerObj.AddComponent<RespawnMarker>();
            rm.respawnFacingRight = true;

            HKBenchBossRespawnPlugin.DeferredBenchRestore = pending;
            HKBenchBossRespawnPlugin.PendingAnchorWarp = null;
            HKBenchBossRespawnPlugin.IsBenchWarping = false;

            __result = markerObj.transform;
            return false;
        }

        [HarmonyPatch(typeof(HeroController), "LocateSpawnPoint")]
        [HarmonyPostfix]
        private static void LocateSpawnPoint_Postfix(HeroController __instance, ref Transform __result)
        {
            if (!HKBenchBossRespawnPlugin.IsBenchWarping) return;
            HKBenchBossRespawnPlugin.IsBenchWarping = false;

            if (__result != null) return;

            GameObject[] points = GameObject.FindGameObjectsWithTag("RespawnPoint");
            if (points == null || points.Length == 0) return;

            GameObject chosen = null;
            foreach (GameObject go in points)
            {
                if (go == null) continue;
                if (FSMUtility.LocateFSM(go, "Bench Control") != null)
                {
                    chosen = go;
                    break;
                }
            }
            if (chosen == null) chosen = points[0];

            if (chosen != null)
            {
                PlayerData pd = __instance != null ? __instance.playerData : PlayerData.instance;
                if (pd != null) pd.respawnMarkerName = chosen.name;
                __result = chosen.transform;
            }
        }

        [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.SetBenchRespawn), new Type[] { typeof(string), typeof(string), typeof(int), typeof(bool) })]
        [HarmonyPostfix]
        private static void SetBenchRespawn_Str_Postfix(PlayerData __instance, string spawnMarker, string sceneName, int spawnType)
        {
            HKBenchBossRespawnPlugin.Instance?.RecordBench(sceneName, spawnMarker, spawnType, __instance != null ? __instance.mapZone : MapZone.NONE);
        }

        [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.SetBenchRespawn), new Type[] { typeof(RespawnMarker), typeof(string), typeof(int) })]
        [HarmonyPostfix]
        private static void SetBenchRespawn_Marker_Postfix(PlayerData __instance, RespawnMarker spawnMarker, string sceneName, int spawnType)
        {
            string markerName = spawnMarker != null ? spawnMarker.gameObject.name : "RestBench";
            HKBenchBossRespawnPlugin.Instance?.RecordBench(sceneName, markerName, spawnType, __instance != null ? __instance.mapZone : MapZone.NONE);
        }
    }
}
