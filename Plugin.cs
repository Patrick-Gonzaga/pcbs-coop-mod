using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PCBSCoop
{
    [BepInPlugin("com.patrick.pcbscoop", "PCBS Coop", "2.3.0")]
    public class Plugin : BaseUnityPlugin
    {
        ConfigEntry<string> cfgName, cfgHost;
        ConfigEntry<int> cfgPort;
        NetSession net = new NetSession();
        Dictionary<int, Avatar> avatars = new Dictionary<int, Avatar>();
        float sendTimer;
        bool showUi = true;
        PlayerController player;
        PlayerState lastGood; bool haveGood;

        void Awake()
        {
            cfgName = Config.Bind("Coop", "Nome", System.Environment.UserName, "Nome mostrado aos amigos");
            cfgHost = Config.Bind("Coop", "EnderecoDoHost", "127.0.0.1", "IP do host (use o IP do ZeroTier/Radmin/Tailscale)");
            cfgPort = Config.Bind("Coop", "Porta", 27015, "Porta UDP");
            Wallet.Net = net; Wallet.Log = Logger;
            InvSync.Net = net; InvSync.Log = Logger;
            net.Rel.Message += InvSync.OnMessage;
            net.Rel.ClientReady += InvSync.OnClientReady;
            net.CashRequest += Wallet.ApplyRequest;
            net.CashSet += Wallet.ApplySet;
            new HarmonyLib.Harmony("com.patrick.pcbscoop").PatchAll(typeof(Wallet).Assembly);
            net.PeerLeft += id => { Avatar a; if (avatars.TryGetValue(id, out a)) { a.Destroy(); avatars.Remove(id); } };
            Logger.LogInfo("PCBS Coop 2.3 carregado. F8=Host  F9=Entrar  F10=Sair  F7=ocultar painel");
        }

        void OnDestroy() { net.Stop(); }

        void Update()
        {
            if (Input.GetKeyDown(KeyCode.F7)) showUi = !showUi;
            if (Input.GetKeyDown(KeyCode.F8)) { Wallet.Reset(); InvSync.Reset(); try { net.StartHost(cfgPort.Value, cfgName.Value); } catch (System.Exception e) { net.Status = "Erro: " + e.Message; } }
            if (Input.GetKeyDown(KeyCode.F9)) { Wallet.Reset(); InvSync.Reset(); try { net.StartClient(cfgHost.Value, cfgPort.Value, cfgName.Value, Time.realtimeSinceStartup); } catch (System.Exception e) { net.Status = "Erro: " + e.Message; } }
            if (Input.GetKeyDown(KeyCode.F10)) { net.Stop(); ClearAvatars(); Wallet.Reset(); InvSync.Reset(); }

            float now = Time.realtimeSinceStartup;
            net.Poll(now);
            Wallet.Tick(now);
            InvSync.Tick(now);
            if (!net.Active) return;

            sendTimer += Time.unscaledDeltaTime;
            if (sendTimer >= 0.05f)
            {
                sendTimer = 0f;
                if (player == null) player = Object.FindObjectOfType<PlayerController>();
                string sceneNow = SceneManager.GetActiveScene().name;
                if (player != null && player.MainCamera != null)
                {
                    Transform t = player.transform; Transform c = player.MainCamera.transform;
                    lastGood = new PlayerState();
                    lastGood.Scene = sceneNow;
                    lastGood.X = t.position.x; lastGood.Y = t.position.y; lastGood.Z = t.position.z;
                    lastGood.Yaw = c.eulerAngles.y; lastGood.Pitch = c.eulerAngles.x;
                    haveGood = true;
                    net.SendMyState(lastGood, now);
                }
                else if (haveGood && lastGood.Scene == sceneNow) net.SendMyState(lastGood, now);   // usando o PC: fica parado onde estava
                else net.SendMyState(new PlayerState { Scene = "" }, now);
            }
            UpdateAvatars();
        }

        void UpdateAvatars()
        {
            string myScene = SceneManager.GetActiveScene().name;
            foreach (var kv in net.Peers)
            {
                var s = kv.Value; Avatar a;
                bool visible = s.Scene == myScene && !string.IsNullOrEmpty(s.Scene);
                if (!avatars.TryGetValue(kv.Key, out a))
                {
                    if (!visible) continue;
                    a = new Avatar(s.Name); avatars[kv.Key] = a;
                }
                a.SetVisible(visible);
                if (visible) a.Move(new Vector3(s.X, s.Y, s.Z), s.Yaw, s.Name);
            }
        }

        void ClearAvatars() { foreach (var a in avatars.Values) a.Destroy(); avatars.Clear(); }

        void LateUpdate()
        {
            Camera cam = Camera.main;
            if (cam == null && player != null) cam = player.MainCamera;
            if (cam != null) foreach (var a in avatars.Values) a.FaceCamera(cam.transform);
        }

        void OnGUI()
        {
            if (!showUi) return;
            GUI.Box(new Rect(10, 10, 330, 138), "PCBS Coop");
            GUI.Label(new Rect(18, 30, 320, 20), net.Status + "  (amigos: " + net.Peers.Count + ")");
            GUI.Label(new Rect(18, 48, 320, 36), "F8 Host | F9 Entrar (" + cfgHost.Value + ":" + cfgPort.Value + ") | F10 Sair | F7 ocultar");
            string w;
            if (net.Active && !net.IsHost && !Wallet.HasHost) w = "Carteira compartilhada: aguardando o host...";
            else w = "Carteira compartilhada: $" + Wallet.LastCash + "  Rep " + Wallet.LastKudos;
            GUI.Label(new Rect(18, 84, 320, 18), w);
            string dbg = !net.Active ? "" : net.IsHost ? "enviados ao amigo: " + Wallet.TxCount : "recebidos do host: " + Wallet.RxCount;
            if (!string.IsNullOrEmpty(Wallet.LastError)) dbg += "  ERRO: " + Wallet.LastError;
            GUI.Label(new Rect(18, 102, 320, 20), dbg);
            string inv = !net.Active ? "" : net.IsHost
                ? "Inventario: " + InvSync.Count + " itens | enviados: " + InvSync.EventsSent
                : (InvSync.Synced ? "Inventario sincronizado: " : (net.Rel.Connected ? "Inventario: aguardando o host... " : "Inventario: conectando canal... ")) + InvSync.Count + " itens";
            if (!string.IsNullOrEmpty(InvSync.Info)) inv += "  " + InvSync.Info;
            else if (!string.IsNullOrEmpty(net.Rel.Error)) inv += "  " + net.Rel.Error;
            GUI.Label(new Rect(18, 120, 320, 20), inv);
        }
    }

    class Avatar
    {
        GameObject root, label;
        TextMesh tm;
        public Avatar(string name)
        {
            root = new GameObject("CoopAvatar");
            Object.DontDestroyOnLoad(root);
            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.transform.SetParent(root.transform, false);
            body.transform.localPosition = new Vector3(0, 0.9f, 0);
            body.transform.localScale = new Vector3(0.5f, 0.9f, 0.5f);
            Object.Destroy(body.GetComponent<Collider>());
            var rend = body.GetComponent<Renderer>();
            rend.material.color = new Color(0.2f, 0.7f, 1f);
            label = new GameObject("Label");
            label.transform.SetParent(root.transform, false);
            label.transform.localPosition = new Vector3(0, 2.1f, 0);
            tm = label.AddComponent<TextMesh>();
            tm.text = Short(name); tm.characterSize = 0.04f; tm.fontSize = 48;
            tm.anchor = TextAnchor.MiddleCenter; tm.color = Color.white;
            Font f = Resources.GetBuiltinResource<Font>("Arial.ttf");
            if (f != null) { tm.font = f; label.GetComponent<MeshRenderer>().material = f.material; }
        }
        static string Short(string n) { if (n == null) return ""; return n.Length > 12 ? n.Substring(0, 12) + "..." : n; }
        public void SetVisible(bool v) { if (root != null && root.activeSelf != v) root.SetActive(v); }
        public void Move(Vector3 pos, float yaw, string name)
        {
            // posicao do PlayerController: assume pes no chao; ajuste depois se flutuar/afundar
            root.transform.position = Vector3.Lerp(root.transform.position, pos, 0.5f);
            root.transform.rotation = Quaternion.Euler(0, yaw, 0);
            string sn = Short(name); if (tm.text != sn) tm.text = sn;
        }
        public void FaceCamera(Transform cam) { if (label != null) label.transform.rotation = cam.rotation; }
        public void Destroy() { if (root != null) Object.Destroy(root); }
    }
}
