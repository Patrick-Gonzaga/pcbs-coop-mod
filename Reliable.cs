using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace PCBSCoop
{
    // Canal TCP confiavel (mensagens com tamanho na frente) para dados que nao podem se perder:
    // inventario, depois jobs e e-mails. O UDP continua cuidando de posicao e carteira.
    public class Reliable
    {
        public delegate void MsgHandler(int clientId, byte[] payload);
        public delegate void ClientHandler(int clientId);
        public event MsgHandler Message;          // host: (id do amigo, dados) | cliente: (0, dados)
        public event ClientHandler ClientReady;   // host: amigo identificou o canal
        public event ClientHandler ClientGone;    // host: canal do amigo caiu

        public string Error = "";
        public bool Connected { get { return clientConn != null; } }

        const byte IDENT = 1;
        const int MaxFrame = 1024 * 1024;

        class Conn
        {
            public TcpClient Tcp;
            public byte[] Acc = new byte[MaxFrame + 16]; public int Len; public int Id = -1;
            public bool Dead;
            public byte[] Out = new byte[4096]; public int OutLen;
        }

        TcpListener listener;
        List<Conn> hostConns = new List<Conn>();
        Dictionary<int, Conn> byId = new Dictionary<int, Conn>();

        Conn clientConn; TcpClient connecting; IAsyncResult connAr;
        IPEndPoint target; int myId = -1; float nextTry; bool isClient;

        public void StartHost(int port)
        {
            Stop();
            try { listener = new TcpListener(IPAddress.Any, port); listener.Start(); Error = ""; }
            catch (Exception e) { listener = null; Error = "TCP: " + e.Message; }
        }

        public void StartClient(IPEndPoint server)
        {
            Stop(); target = server; isClient = true; myId = -1;
        }

        public void SetMyId(int id) { myId = id; nextTry = 0f; }

        public void Stop()
        {
            try { if (listener != null) listener.Stop(); } catch { }
            listener = null;
            foreach (var c in hostConns) Close(c);
            hostConns.Clear(); byId.Clear();
            if (clientConn != null) Close(clientConn);
            clientConn = null;
            try { if (connecting != null) connecting.Close(); } catch { }
            connecting = null; connAr = null; isClient = false; myId = -1;
        }

        public void DropClient(int id)
        {
            Conn c;
            if (byId.TryGetValue(id, out c)) { Close(c); byId.Remove(id); hostConns.Remove(c); }
        }

        static void Close(Conn c)
        {
            if (c == null) return;
            c.Dead = true;
            try { if (c.Tcp != null) c.Tcp.Close(); } catch { }
        }

        // ---- envio ----
        static bool SendFrame(Conn c, byte[] payload)
        {
            if (c == null || c.Dead) return false;
            int need = c.OutLen + 4 + payload.Length;
            if (need > 8 * MaxFrame) { c.Dead = true; return false; }     // amigo parou de ler: desiste
            if (need > c.Out.Length)
            {
                byte[] nb = new byte[Math.Max(need, c.Out.Length * 2)];
                Buffer.BlockCopy(c.Out, 0, nb, 0, c.OutLen);
                c.Out = nb;
            }
            BitConverter.GetBytes(payload.Length).CopyTo(c.Out, c.OutLen);
            Buffer.BlockCopy(payload, 0, c.Out, c.OutLen + 4, payload.Length);
            c.OutLen += 4 + payload.Length;
            Flush(c);
            return !c.Dead;
        }

        // manda o que der agora; o resto fica na fila e sai nos proximos quadros
        static void Flush(Conn c)
        {
            if (c.Dead || c.OutLen == 0) return;
            try
            {
                while (c.OutLen > 0)
                {
                    int n = c.Tcp.Client.Send(c.Out, 0, c.OutLen, SocketFlags.None);
                    if (n <= 0) break;
                    c.OutLen -= n;
                    if (c.OutLen > 0) Buffer.BlockCopy(c.Out, n, c.Out, 0, c.OutLen);
                }
            }
            catch (SocketException e)
            {
                if (e.SocketErrorCode != SocketError.WouldBlock) c.Dead = true;
            }
            catch { c.Dead = true; }
        }

        public bool SendToHost(byte[] payload) { return SendFrame(clientConn, payload); }

        public bool SendToClient(int id, byte[] payload)
        {
            Conn c; return byId.TryGetValue(id, out c) && SendFrame(c, payload);
        }

        public void BroadcastToClients(byte[] payload)
        {
            foreach (var kv in byId) SendFrame(kv.Value, payload);
        }

        public int ClientCount { get { return byId.Count; } }

        // ---- recepcao ----
        public void Poll(float now)
        {
            if (listener != null)
            {
                try
                {
                    while (listener.Pending())
                    {
                        var tc = listener.AcceptTcpClient(); tc.NoDelay = true; tc.Client.Blocking = false;
                        hostConns.Add(new Conn { Tcp = tc });
                    }
                }
                catch (Exception e) { Error = "TCP accept: " + e.Message; }

                var gone = new List<Conn>();
                foreach (var c in hostConns)
                {
                    ReadFrames(c, true);
                    Flush(c);
                    if (c.Dead) gone.Add(c);
                }
                foreach (var c in gone)
                {
                    hostConns.Remove(c);
                    if (c.Id >= 0 && byId.ContainsKey(c.Id) && byId[c.Id] == c) { byId.Remove(c.Id); if (ClientGone != null) ClientGone(c.Id); }
                    Close(c);
                }
            }

            if (isClient)
            {
                if (clientConn != null)
                {
                    ReadFrames(clientConn, false);
                    Flush(clientConn);
                    if (clientConn.Dead) { Close(clientConn); clientConn = null; nextTry = now + 2f; }
                }
                else if (connecting != null)
                {
                    if (connAr.IsCompleted)
                    {
                        try
                        {
                            connecting.EndConnect(connAr);
                            connecting.NoDelay = true; connecting.Client.Blocking = false;
                            var c = new Conn { Tcp = connecting };
                            byte[] id = new byte[5]; id[0] = IDENT; BitConverter.GetBytes(myId).CopyTo(id, 1);
                            clientConn = c;
                            if (!SendFrame(c, id)) { Close(c); clientConn = null; nextTry = now + 2f; }
                            Error = "";
                        }
                        catch (Exception e) { Error = "TCP: " + e.Message; try { connecting.Close(); } catch { } nextTry = now + 2f; }
                        connecting = null; connAr = null;
                    }
                }
                else if (myId >= 0 && target != null && now >= nextTry)
                {
                    try { connecting = new TcpClient(); connAr = connecting.BeginConnect(target.Address, target.Port, null, null); }
                    catch (Exception e) { Error = "TCP: " + e.Message; connecting = null; nextTry = now + 2f; }
                }
            }
        }

        void ReadFrames(Conn c, bool host)
        {
            if (c.Dead) return;
            try
            {
                Socket sock = c.Tcp.Client;
                while (sock.Available > 0)
                {
                    int n = sock.Receive(c.Acc, c.Len, c.Acc.Length - c.Len, SocketFlags.None);
                    if (n <= 0) { c.Dead = true; return; }
                    c.Len += n;
                    if (!Parse(c, host)) { c.Dead = true; return; }
                }
                // conexao fechada pelo outro lado?
                if (sock.Poll(0, SelectMode.SelectRead) && sock.Available == 0) c.Dead = true;
            }
            catch (SocketException e) { if (e.SocketErrorCode != SocketError.WouldBlock) c.Dead = true; }
            catch { c.Dead = true; }
        }

        bool Parse(Conn c, bool host)
        {
            while (c.Len >= 4)
            {
                int len = BitConverter.ToInt32(c.Acc, 0);
                if (len <= 0 || len > MaxFrame) return false;
                if (c.Len < 4 + len) break;
                byte[] p = new byte[len];
                Buffer.BlockCopy(c.Acc, 4, p, 0, len);
                c.Len -= 4 + len;
                Buffer.BlockCopy(c.Acc, 4 + len, c.Acc, 0, c.Len);

                if (host && c.Id < 0)
                {
                    if (p[0] == IDENT && p.Length >= 5)
                    {
                        c.Id = BitConverter.ToInt32(p, 1);
                        Conn old;
                        if (byId.TryGetValue(c.Id, out old) && old != c) Close(old);   // conexao antiga do mesmo amigo
                        byId[c.Id] = c;
                        if (ClientReady != null) ClientReady(c.Id);
                    }
                    continue;
                }
                if (Message != null) Message(host ? c.Id : 0, p);
            }
            return true;
        }
    }
}
