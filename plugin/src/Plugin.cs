using System;
using System.Collections;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace SjgPatch
{
    /// <summary>
    /// Soviet Jump Game - client patch.
    ///
    /// The game's live services (Steam-auth -&gt; PlayFab -&gt; api.fantasticpassion.games)
    /// are shut down, so the client hangs forever on the authentication screen.
    /// This plugin lets the client reach the main menu, play offline (Practice), host a
    /// local bot match, browse/join servers from a self-hosted backend, and point the
    /// client at that backend.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public class SjgPlugin : BaseUnityPlugin
    {
        public const string Guid = "games.gfi.sjg.patch";
        public const string Name = "Soviet Jump Game Patch";
        public const string Version = "1.3.1";

        /// <summary>Fallback backend used when Server.ApiBaseUrl is left empty.</summary>
        internal const string DefaultApiBase = "sjg.dnd.wtf";

        internal static SjgPlugin Instance;
        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> OfflineMode;
        internal static ConfigEntry<bool> ForceDeveloper;
        internal static ConfigEntry<string> ApiBaseUrl;

        internal static ConfigEntry<bool> HostLocalMatches;
        internal static ConfigEntry<string> MatchMap;
        internal static ConfigEntry<int> BotCount;
        internal static ConfigEntry<string> HostHotkey;
        internal static ConfigEntry<int> HostPort;
        internal static ConfigEntry<bool> RegisterWithServer;

        internal static ConfigEntry<string> DirectConnectAddress;
        internal static ConfigEntry<string> ConnectHotkey;
        internal static ConfigEntry<string> ServerBrowserHotkey;
        internal static ConfigEntry<string> MatchmakingAction;
        internal static ConfigEntry<bool> ForceServerPort;
        internal static ConfigEntry<bool> KeepAliveWhenEmpty;
        internal static ConfigEntry<bool> HoldRoundWithoutPlayers;
        internal static ConfigEntry<int> LobbyWaitSeconds;
        internal static ConfigEntry<int> LobbyReservedSlots;

        /// <summary>
        /// The configured backend URL, normalised to something the game can use. A bare host
        /// (the default, "sjg.dnd.wtf") is assumed to be HTTPS; an explicit scheme is honoured
        /// so a local server can be given as e.g. http://127.0.0.1:8080/ .
        /// </summary>
        internal static string ApiBase
        {
            get
            {
                string value = ApiBaseUrl == null ? "" : ApiBaseUrl.Value.Trim();
                // An empty value (e.g. a stale config written by an older installer) still
                // means "use the default server", so click-to-play keeps working.
                if (value.Length == 0)
                    value = DefaultApiBase;
                if (value.IndexOf("://", StringComparison.Ordinal) < 0)
                    value = "https://" + value;
                // This build's Mono runtime has no string.TrimEnd(char); pass a char array.
                return value.TrimEnd(new[] { '/' });
            }
        }

        internal static bool HasApi => !string.IsNullOrEmpty(ApiBase);

        internal static string ApiUrl(string path)
        {
            return ApiBase + "/" + path.TrimStart(new[] { '/' });
        }

        /// <summary>
        /// The UDP port this instance's Bolt server binds/advertises. The SJG_HOST_PORT environment
        /// variable wins over the config so a multi-instance launcher can give each game process its
        /// own port without touching the shared BepInEx config.
        /// </summary>
        internal static ushort EffectiveHostPort
        {
            get
            {
                try
                {
                    string env = Environment.GetEnvironmentVariable("SJG_HOST_PORT");
                    int port;
                    if (!string.IsNullOrEmpty(env) && int.TryParse(env, out port) && port > 0 && port <= 65535)
                        return (ushort)port;
                }
                catch { }
                return (ushort)Mathf.Clamp(HostPort == null ? 42010 : HostPort.Value, 1, 65535);
            }
        }

        /// <summary>
        /// The address this instance advertises in its heartbeat. SJG_PUBLIC_HOST (set on the
        /// deployed game servers) wins; empty means "the backend substitutes the request's source IP".
        /// </summary>
        internal static string AdvertiseAddress
        {
            get
            {
                try
                {
                    string env = Environment.GetEnvironmentVariable("SJG_PUBLIC_HOST");
                    if (!string.IsNullOrEmpty(env))
                        return env.Trim();
                }
                catch { }
                return "";
            }
        }

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            OfflineMode = Config.Bind("General", "OfflineMode", true,
                "Short-circuit the dead Steam/PlayFab/backend authentication and run a local offline session.");
            ForceDeveloper = Config.Bind("General", "ForceDeveloper", true,
                "Force ClientPermission.IsDeveloper = true (unlocks the in-game dev console and debug tools).");
            ApiBaseUrl = Config.Bind("Server", "ApiBaseUrl", "sjg.dnd.wtf",
                "Base URL of the Soviet Jump Game backend. A bare host is assumed to be HTTPS "
                + "(sjg.dnd.wtf -> https://sjg.dnd.wtf/); include a scheme for a local server, "
                + "e.g. http://127.0.0.1:8080/ . Enables the server browser and matchmaking.");

            HostLocalMatches = Config.Bind("LocalMatch", "HostLocalMatches", true,
                "When you pick MATCHMAKING, host a local server with bots instead of contacting the dead services.");
            MatchMap = Config.Bind("LocalMatch", "MatchMap", "Soviet Jump Game Map A",
                "Map to host locally: 'Soviet Jump Game Map A' / 'Soviet Jump Game Map B' / 'Soviet Jump Game Map Moon' / 'Soviet Jump Game Tutorial'.");
            BotCount = Config.Bind("LocalMatch", "BotCount", 20,
                "Number of bots a locally-hosted server spawns.");
            HostPort = Config.Bind("LocalMatch", "HostPort", 42010,
                "UDP port a locally-hosted match listens on.");
            HostHotkey = Config.Bind("LocalMatch", "HostHotkey", "F8",
                "Hotkey to host a local bot match from anywhere (empty to disable).");
            RegisterWithServer = Config.Bind("LocalMatch", "RegisterWithServer", true,
                "Advertise a locally-hosted match to the backend so it shows up in server browsers.");

            DirectConnectAddress = Config.Bind("Server", "DirectConnectAddress", "sjg.dnd.wtf:42010",
                "The server to join, as host:port. Defaults to the public server.");
            ConnectHotkey = Config.Bind("Server", "ConnectHotkey", "F6",
                "Hotkey to join Server.DirectConnectAddress (empty to disable).");
            ServerBrowserHotkey = Config.Bind("Server", "ServerBrowserHotkey", "F9",
                "Hotkey to log the server list (requires Server.ApiBaseUrl). Empty to disable.");
            MatchmakingAction = Config.Bind("Server", "MatchmakingMode", "Auto",
                "What the MATCHMAKING button does: 'Auto' (join the default server, else host a local bot match), "
                + "'Host' (local bot match), 'Connect' (join Server.DirectConnectAddress), or 'Vanilla'.");

            ForceServerPort = Config.Bind("Server", "ForceServerPort", true,
                "Pin every Bolt server (including the headless game server) to HostPort instead of a random port.");

            KeepAliveWhenEmpty = Config.Bind("Server", "KeepAliveWhenEmpty", true,
                "On a dedicated server, keep running when nobody is connected. The game normally shuts the "
                + "server down the moment a round starts with zero Bolt connections (ZeroPlayersWhileRoundInProgress), "
                + "which makes a public server unreachable between restarts. Suppress that one shutdown so clients "
                + "can join at any time; a completed match still ends the server as usual.");

            HoldRoundWithoutPlayers = Config.Bind("Server", "HoldRoundWithoutPlayers", true,
                "Hold the pre-round countdown while nobody is connected. Otherwise the server starts a round "
                + "automatically a few seconds after the map loads and the bots play it out; a player who joins "
                + "then spawns into the closing wall and loses instantly. With this on, the first player to connect "
                + "gets a fresh round from the start.");

            LobbyWaitSeconds = Config.Bind("Server", "LobbyWaitSeconds", 60,
                "On a dedicated server, keep holding the pre-round countdown for this many seconds after the "
                + "first player connects, so friends have time to join the same match. 0 = start the countdown "
                + "as soon as the first player connects.");

            LobbyReservedSlots = Config.Bind("Server", "LobbyReservedSlots", 5,
                "Player slots kept free in the lobby for humans. Bots fill up to (MatchSize - "
                + "LobbyReservedSlots), so the lobby always has bots but friends can still join.");

            var harmony = new Harmony(Guid);
            harmony.PatchAll(typeof(Patches));
            Patches.PatchBoltServerPort(harmony);
            Patches.PatchBoltInputReader(harmony);
            Log.LogInfo(Name + " " + Version + " loaded (OfflineMode=" + OfflineMode.Value + ").");

            // Make sure the headless server actually accepts connections: its own
            // ServerCallbacks is scene-scoped and never appears without a map scene.
            ServerBootstrapBehaviour.Install();

            StartCoroutine(Bootstrap());
        }

        private void Update()
        {
            HandleHotkey(HostHotkey, delegate { LocalMatch.Host(); });
            HandleHotkey(ConnectHotkey, delegate { LocalMatch.JoinConfigured(); });
            HandleHotkey(ServerBrowserHotkey, delegate
            {
                ServerBrowser.Refresh();
                foreach (string line in ServerBrowser.Describe())
                    Log.LogInfo("[servers] " + line);
            });
        }

        private void HandleHotkey(ConfigEntry<string> entry, Action action)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Value))
                return;

            try
            {
                KeyCode key;
                if (Enum.TryParse(entry.Value, true, out key) && Input.GetKeyDown(key))
                    action();
            }
            catch (Exception e)
            {
                Log.LogError("Invalid hotkey '" + entry.Value + "': " + e.Message);
                entry.Value = "";
            }
        }

        internal void OnHosted(ushort port, string map)
        {
            if (!HasApi || !RegisterWithServer.Value)
                return;
            HeartbeatBehaviour.Start(port, map);
        }

        /// <summary>
        /// Advertise whatever Bolt server we end up running. The headless server creates its own
        /// session (so the host hotkey never fires there), and a local host's OnHosted() may race;
        /// this watcher makes sure a running server always registers in the server browser.
        /// </summary>
        private static bool _serverBots;

        private IEnumerator HeartbeatWatch()
        {
            while (true)
            {
                yield return new WaitForSeconds(2f);

                try
                {
                    if (!BoltNetwork.IsServer)
                        continue;

                    SeedServerBots();

                    if (HasApi && RegisterWithServer.Value)
                        HeartbeatBehaviour.Start(EffectiveHostPort, MatchMap.Value);
                }
                catch { }
            }
        }

        /// <summary>
        /// A headless (or hotkey-less) server never runs LocalMatch.Host(), so seed the bot
        /// amount here too. RoundManager.GetTargetBotPlayerCount then keeps the lobby topped up
        /// with bots until real players take the slots.
        /// </summary>
        private static void SeedServerBots()
        {
            if (_serverBots)
                return;

            try
            {
                NetworkDebugSettings nds = NetworkDebugSettings.Instance;
                if (nds == null)
                    return;

                if (nds.ServerBotAmount == 0u)
                    nds.ServerBotAmount = (uint)Mathf.Max(0, BotCount.Value);
                nds.ServerBotSkinRandomization = false;
                nds.ClientBotSkinRandomization = false;
                _serverBots = true;
                Log.LogInfo("Server bot amount seeded: " + nds.ServerBotAmount);
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not seed server bots: " + e.Message);
            }
        }

        private IEnumerator Bootstrap()
        {
            if (HasApi)
                Patches.RedirectApi(ApiBase);

            while (UnityEngine.Object.FindObjectOfType<PlayFabManager>() == null)
                yield return null;

            StartCoroutine(HeartbeatWatch());

            if (OfflineMode.Value)
            {
                OfflineSession.Initialize();
                while (true)
                {
                    yield return new WaitForSeconds(1f);
                    if (UnityEngine.Object.FindObjectOfType<PlayFabManager>() != null
                        && PlayFabManager.Instance.CurrentPlayer == null)
                    {
                        OfflineSession.Initialize();
                    }
                }
            }
        }
    }
}
