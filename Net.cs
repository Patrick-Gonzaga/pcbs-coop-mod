using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PCBSCoop
{
    public struct PlayerState
    {
        public int Id; public string Name; public string Scene;
        public float X, Y, Z, Yaw, Pitch;
    }

    // UDP simples: o host (id 0) retransmite o estado de cada jogador para os outros.
    public class NetSession
    {
        const byte HELLO = 0, STATE = 1, LEAVE = 2, WELCOME = 3, CASHREQ = 4, CASHACK = 5, CASHSET = 6;
        const float Timeout = 6f;

        public Reliable Rel = new Reliable();
        public int ClientCount { get { return clients.Count; } }
        public bool IsHost { get; private set; }
        public bool Active { get; private set; }
        public int MyId { get; private set; }
        public string Status = "Desconectado";
        public Dictionary<int, PlayerState> Peers = new Dictionary<int, PlayerState>();
        public event Action<int> PeerLeft;
        // Fase 2A: carteira compartilhada. kind: 0=AddCash 1=SpendCash 2=AddKudos
        public delegate void CashReqHandler(int client, byte kind, int amount, bool force);
        public delegate void CashSetHandler(int cash, int kudos);
        public event CashReqHandler CashRequest;   // (host) pedido de um cliente
        public event CashSetHandler CashSet;                    // (cliente) valor autoritativo do host

        class Pending { public byte Kind; public int Amount; public bool Force; public float Last; }
        Dictionary<int, Pending> pending = new Dictionary<int, Pending>();
        Dictionary<int, Dictionary<int, bool>> seen = new Dictionary<int, Dictionary<int, bool>>();
        int seqNext = 1;

        Socket sock;
        IPEndPoint server;                                   // cliente -> host
        Dictionary<int, IPEndPoint> clients = new Dictionary<int, IPEndPoint>(); // host
        Dictionary<int, float> lastSeen = new Dictionary<int, float>();
        int nextId = 1;
        float lastRecvFromHost;
        byte[] buf = new byte[1024];
        string myName = "Jogador";

        public void StartHost(int port, string name)
        {
            Stop(); myName = name;
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Bind(new IPEndPoint(IPAddress.Any, port));
            sock.Blocking = false;
            IsHost = true; Active = true; MyId = 0;
            Rel.StartHost(port);
            Status = "Host na porta " + port;
        }

        public void StartClient(string host, int port, string name, float now)
        {
            Stop(); myName = name;
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip)) ip = Dns.GetHostAddresses(host)[0];
            server = new IPEndPoint(ip, port);
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Bind(new IPEndPoint(IPAddress.Any, 0));
            sock.Blocking = false;
            IsHost = false; Active = true; MyId = -1; lastRecvFromHost = now;
            Rel.StartClient(server);
            Status = "Conectando a " + host + ":" + port + "...";
            SendHello();
        }

        public void Stop()
        {
            Rel.Stop();
            if (sock != null)
            {
                try
                {
                    byte[] b = { LEAVE, (byte)(MyId < 0 ? 255 : MyId) };
                    if (IsHost) foreach (var c in clients.Values) sock.SendTo(b, c);
                    else if (server != null) sock.SendTo(b, server);
                }
                catch { }
                try { sock.Close(); } catch { }
            }
            sock = null; Active = false; IsHost = false; MyId = -1;
            clients.Clear(); lastSeen.Clear(); Peers.Clear(); pending.Clear(); seen.Clear(); Status = "Desconectado";
        }

        void SendHello()
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            w.Write(HELLO); w.Write(myName);
            sock.SendTo(ms.ToArray(), server);
        }

        public void SendMyState(PlayerState s, float now)
        {
            if (!Active) return;
            if (!IsHost && MyId < 0) { if ((int)(now * 2) != (int)((now - 0.05f) * 2)) SendHello(); return; }
            s.Id = MyId; s.Name = myName;
            byte[] data = Encode(s);
            if (IsHost) foreach (var c in clients.Values) sock.SendTo(data, c);
            else sock.SendTo(data, server);
        }

        public void SendCashRequest(byte kind, int amount, bool force, float now)
        {
            if (!Active || IsHost || MyId < 0) return;
            int seq = seqNext++;
            pending[seq] = new Pending { Kind = kind, Amount = amount, Force = force, Last = now };
            SendReq(seq, pending[seq]);
        }

        void SendReq(int seq, Pending p)
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            w.Write(CASHREQ); w.Write(seq); w.Write(p.Kind); w.Write(p.Amount); w.Write(p.Force);
            sock.SendTo(ms.ToArray(), server);
        }

        public void BroadcastCash(int cash, int kudos)
        {
            if (!Active || !IsHost || clients.Count == 0) return;
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            w.Write(CASHSET); w.Write(cash); w.Write(kudos);
            byte[] b = ms.ToArray();
            foreach (var c in clients.Values) sock.SendTo(b, c);
        }

        public void Poll(float now)
        {
            if (!Active) return;
            Rel.Poll(now);
            if (!IsHost && pending.Count > 0)
                foreach (var kv in new List<KeyValuePair<int, Pending>>(pending))
                    if (now - kv.Value.Last > 0.3f) { kv.Value.Last = now; SendReq(kv.Key, kv.Value); }
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (sock != null && sock.Available > 0)
            {
                int n;
                try { n = sock.ReceiveFrom(buf, ref any); } catch { break; }
                Handle((IPEndPoint)any, n, now);
            }
            if (IsHost)
            {
                var dead = new List<int>();
                foreach (var kv in lastSeen) if (now - kv.Value > Timeout) dead.Add(kv.Key);
                foreach (int id in dead) DropClient(id);
                Status = "Host - " + clients.Count + " amigo(s)";
            }
            else if (MyId >= 0 && now - lastRecvFromHost > Timeout)
            {
                Stop(); Status = "Conexao perdida";
            }
        }

        void DropClient(int id)
        {
            clients.Remove(id); lastSeen.Remove(id); Peers.Remove(id); Rel.DropClient(id);
            var b = new byte[] { LEAVE, (byte)id };
            foreach (var c in clients.Values) sock.SendTo(b, c);
            if (PeerLeft != null) PeerLeft(id);
        }

        void Handle(IPEndPoint from, int n, float now)
        {
            var r = new BinaryReader(new MemoryStream(buf, 0, n));
            byte type = r.ReadByte();
            if (IsHost)
            {
                if (type == HELLO)
                {
                    string name = r.ReadString();
                    int id = -1;
                    foreach (var kv in clients) if (kv.Value.Equals(from)) id = kv.Key;
                    if (id < 0) { id = nextId++; clients[id] = from; }
                    lastSeen[id] = now;
                    var ms = new MemoryStream(); var w = new BinaryWriter(ms);
                    w.Write(WELCOME); w.Write((byte)id);
                    sock.SendTo(ms.ToArray(), from);
                }
                else if (type == STATE)
                {
                    var s = Decode(r);
                    int id = -1;
                    foreach (var kv in clients) if (kv.Value.Equals(from)) id = kv.Key;
                    if (id < 0) return;
                    s.Id = id; lastSeen[id] = now; Peers[id] = s;
                    byte[] data = Encode(s);
                    foreach (var kv in clients) if (kv.Key != id) sock.SendTo(data, kv.Value);
                }
                else if (type == LEAVE)
                {
                    foreach (var kv in clients) if (kv.Value.Equals(from)) { DropClient(kv.Key); break; }
                }
                else if (type == CASHREQ)
                {
                    int seq = r.ReadInt32(); byte kind = r.ReadByte(); int amount = r.ReadInt32(); bool force = r.ReadBoolean();
                    int id = -1;
                    foreach (var kv in clients) if (kv.Value.Equals(from)) id = kv.Key;
                    if (id < 0) return;
                    lastSeen[id] = now;
                    Dictionary<int, bool> hs;
                    if (!seen.TryGetValue(id, out hs)) { hs = new Dictionary<int, bool>(); seen[id] = hs; }
                    if (!hs.ContainsKey(seq)) { hs[seq] = true; if (CashRequest != null) CashRequest(id, kind, amount, force); }
                    if (hs.Count > 4000) hs.Clear();
                    var ms = new MemoryStream(); var w = new BinaryWriter(ms);
                    w.Write(CASHACK); w.Write(seq);
                    sock.SendTo(ms.ToArray(), from);
                }
            }
            else
            {
                if (!from.Equals(server)) return;
                lastRecvFromHost = now;
                if (type == WELCOME) { MyId = r.ReadByte(); Status = "Conectado (id " + MyId + ")"; Rel.SetMyId(MyId); }
                else if (type == STATE) { var s = Decode(r); if (s.Id != MyId) Peers[s.Id] = s; }
                else if (type == CASHACK) { pending.Remove(r.ReadInt32()); }
                else if (type == CASHSET) { int c = r.ReadInt32(); int k = r.ReadInt32(); if (CashSet != null) CashSet(c, k); }
                else if (type == LEAVE)
                {
                    int id = r.ReadByte();
                    if (id == 0) { Stop(); Status = "Host encerrou"; }
                    else { Peers.Remove(id); if (PeerLeft != null) PeerLeft(id); }
                }
            }
        }

        static byte[] Encode(PlayerState s)
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            w.Write(STATE); w.Write((byte)s.Id); w.Write(s.Name ?? ""); w.Write(s.Scene ?? "");
            w.Write(s.X); w.Write(s.Y); w.Write(s.Z); w.Write(s.Yaw); w.Write(s.Pitch);
            return ms.ToArray();
        }

        static PlayerState Decode(BinaryReader r)
        {
            var s = new PlayerState();
            s.Id = r.ReadByte(); s.Name = r.ReadString(); s.Scene = r.ReadString();
            s.X = r.ReadSingle(); s.Y = r.ReadSingle(); s.Z = r.ReadSingle();
            s.Yaw = r.ReadSingle(); s.Pitch = r.ReadSingle();
            return s;
        }
    }
}
