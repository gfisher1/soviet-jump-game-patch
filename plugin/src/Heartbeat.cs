using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace SjgPatch
{
    /// <summary>
    /// Advertises a locally-hosted match to the backend (/server/heartbeat) so other players'
    /// server browsers can find it. Runs on its own DontDestroyOnLoad object because the
    /// BepInEx plugin object does not survive a scene load.
    /// </summary>
    internal class HeartbeatBehaviour : MonoBehaviour
    {
        private ushort _port;
        private string _map;
        private bool _started;

        private static bool _active;

        internal static void Start(ushort port, string map)
        {
            if (_active)
                return;
            _active = true;

            var go = new GameObject("SjgHeartbeat");
            UnityEngine.Object.DontDestroyOnLoad(go);
            var hb = go.AddComponent<HeartbeatBehaviour>();
            hb._port = port;
            hb._map = map;
            SjgPlugin.Log.LogInfo("Heartbeat object created (port=" + port + ").");
        }

        private void Start()
        {
            if (!_started)
            {
                _started = true;
                StartCoroutine(Loop());
            }
        }

        private IEnumerator Loop()
        {
            // Wait for Bolt to actually be serving.
            float start = Time.realtimeSinceStartup;
            int i = 0;
            while (!IsServing() && Time.realtimeSinceStartup - start < 60f)
            {
                if (i++ % 60 == 0)
                    SjgPlugin.Log.LogInfo("Heartbeat waiting for Bolt to serve...");
                yield return null;
            }

            if (!IsServing())
            {
                SjgPlugin.Log.LogWarning("Not registering server: Bolt is not serving.");
                yield break;
            }

            string sid = System.Guid.NewGuid().ToString("N").Substring(0, 12);
            string name = "Comrade";
            try { if (Steamworks.SteamClient.IsValid) name = Steamworks.SteamClient.Name; } catch { }

            SjgPlugin.Log.LogInfo("Advertising hosted match to " + SjgPlugin.ApiUrl("server/heartbeat"));

            while (IsServing())
            {
                yield return Send(sid, name);
                yield return new WaitForSeconds(5f);
            }
        }

        private IEnumerator Send(string sid, string name)
        {
            // Report the real match state so matchmaking only routes players to servers they can
            // actually join: a running round means "find another server" (spawning into the closing
            // wall is how late joiners used to die instantly).
            string state = MatchState();
            string body = "{\"SessionId\":\"" + sid + "\",\"Address\":\"" + Esc(SjgPlugin.AdvertiseAddress) + "\",\"Port\":" + _port +
                          ",\"Players\":" + PlayersJson() + ",\"Region\":\"USSR\",\"State\":\"" + state + "\",\"Private\":false" +
                          ",\"Metadata\":{\"Map\":\"" + Esc(_map) + "\",\"MaxPlayers\":20,\"Name\":\"" + Esc(name) + "\"}}";

            UnityWebRequest req = null;
            try
            {
                req = new UnityWebRequest(SjgPlugin.ApiUrl("server/heartbeat"), "POST");
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 5;
            }
            catch (Exception e)
            {
                SjgPlugin.Log.LogWarning("Heartbeat setup failed: " + e.Message);
            }

            if (req != null)
            {
                yield return req.SendWebRequest();
                if (req.isNetworkError || req.isHttpError)
                    SjgPlugin.Log.LogWarning("Heartbeat failed: " + req.error);
                req.Dispose();
            }
        }

        private static string Esc(string s)
        {
            return (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static bool IsServing()
        {
            try { return BoltNetwork.IsServer; }
            catch { return false; }
        }

        /// <summary>
        /// The match phase, from the perspective of somebody deciding whether to join. Only the
        /// waiting area ("gym") accepts new players; once spawn-selection ("hub") begins the match
        /// is effectively under way, and a late joiner would spawn into a closing floor.
        /// </summary>
        private static string MatchState()
        {
            try
            {
                RoundManager rm = RoundManager.CurrentRound;
                IRoundState st = rm == null ? null : rm.state;
                if (st == null || st.InGym)
                    return "AcceptingPlayers";
                if (st.RoundInProgress)
                    return "MatchRunning";
                return "ConfiguringGame";
            }
            catch { return "AcceptingPlayers"; }
        }

        /// <summary>
        /// Human players as a JSON string array. Bots are excluded. A Bolt connection whose
        /// PlayerObject has not registered yet still occupies a match slot, so it is counted too
        /// (as a generic name) - capacity is what matchmaking cares about.
        /// </summary>
        private static string PlayersJson()
        {
            var names = new List<string>();
            try
            {
                foreach (PlayerObject p in PlayerObjectRegistry.Players)
                {
                    if (p == null || p.IsBot)
                        continue;

                    string playerName = "Player";
                    try
                    {
                        if (p.Machine != null && !string.IsNullOrEmpty(p.Machine.Name))
                            playerName = p.Machine.Name;
                    }
                    catch { }
                    names.Add(playerName);
                }
                // Note: deliberately NOT padded to the Bolt connection count - lingering
                // half-open/zombie connections would inflate the reported player count.
            }
            catch { }

            StringBuilder sb = new StringBuilder("[");
            for (int i = 0; i < names.Count; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append('\"').Append(Esc(names[i])).Append('\"');
            }
            return sb.Append(']').ToString();
        }
    }
}
