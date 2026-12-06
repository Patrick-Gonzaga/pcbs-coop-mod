using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;

namespace PCBSCoop
{
    // Fase 2B: inventario compartilhado. O host manda: tudo que entra ou sai do inventario
    // (AddItemToInventory / RemoveItemFromInventory) vira um evento enviado por TCP a todos.
    public static class InvSync
    {
        public delegate void Job();

        public static NetSession Net;
        public static BepInEx.Logging.ManualLogSource Log;
        public static bool Applying;       // estamos aplicando algo vindo da rede
        public static bool Synced;         // cliente: ja recebeu o inventario do host
        public static int Count;           // itens no inventario local (para o painel)
        public static string Info = "";
        public static int EventsApplied, EventsSent;

        // tipos de mensagem (primeiro byte do pacote TCP)
        const byte SNAP = 2, ADD = 3, REMOVE = 4, REQADD = 5, REQREMOVE = 6, CHK = 7, REQSNAP = 8;

        static Queue<Job> queue = new Queue<Job>();
        static List<int> snapWaiting = new List<int>();   // host: amigos esperando o inventario
        static float lastChk, lastCount; static int badChk;
        static bool skipped;

        static CareerStatus Career() { try { return CareerStatus.Get(); } catch { return null; } }

        // ---------- (de)serializacao de PartInstance ----------
        static readonly BindingFlags BF = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        static Dictionary<string, FieldInfo> fields = new Dictionary<string, FieldInfo>();
        static FieldInfo Fld(string n)
        {
            FieldInfo f;
            if (!fields.TryGetValue(n, out f)) { f = typeof(PartInstance).GetField(n, BF); fields[n] = f; }
            return f;
        }
        static object G(PartInstance p, string n) { return Fld(n).GetValue(p); }

        static void Write(BinaryWriter w, PartInstance p)
        {
            w.Write((string)G(p, "m_partId") ?? "");
            w.Write((string)G(p, "m_decorationId") ?? "");
            w.Write((bool)G(p, "m_broken"));
            w.Write((int)G(p, "m_newValue"));
            w.Write((int)G(p, "m_jobId"));
            w.Write((float)G(p, "m_filth"));
            w.Write((float)G(p, "m_siliconLottery"));
            w.Write((bool)G(p, "m_isNew"));
            w.Write((bool)G(p, "m_flipped"));
        }

        static PartInstance Read(BinaryReader r)
        {
            string id = r.ReadString(); string deco = r.ReadString();
            bool broken = r.ReadBoolean(); int nv = r.ReadInt32(); int job = r.ReadInt32();
            float filth = r.ReadSingle(); float lot = r.ReadSingle(); bool isNew = r.ReadBoolean(); bool flipped = r.ReadBoolean();
            var p = new PartInstance(id);
            Fld("m_decorationId").SetValue(p, string.IsNullOrEmpty(deco) ? null : deco);
            Fld("m_broken").SetValue(p, broken);
            Fld("m_newValue").SetValue(p, nv);
            Fld("m_jobId").SetValue(p, job);
            Fld("m_filth").SetValue(p, filth);
            Fld("m_siliconLottery").SetValue(p, lot);
            Fld("m_isNew").SetValue(p, isNew);
            Fld("m_flipped").SetValue(p, flipped);
            return p;
        }

        static string Sig(PartInstance p)
        {
            return (string)G(p, "m_partId") + "|" + (string)G(p, "m_decorationId") + "|" + (bool)G(p, "m_broken") + "|" + (bool)G(p, "m_isNew")
                 + "|" + (int)G(p, "m_newValue") + "|" + (int)G(p, "m_jobId") + "|" + (int)Math.Round((float)G(p, "m_filth") * 1000f)
                 + "|" + (int)Math.Round((float)G(p, "m_siliconLottery") * 10000f) + "|" + (bool)G(p, "m_flipped");
        }

        static int Fnv(string s)
        {
            unchecked { uint h = 2166136261; for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 16777619; } return (int)h; }
        }

        static List<PartInstance> All(CareerStatus cs)
        {
            var l = new List<PartInstance>();
            foreach (PartInstance p in cs.GetInventory()) if (p != null) l.Add(p);
            foreach (PartInstance p in cs.GetPeripheralInventory()) if (p != null) l.Add(p);
            return l;
        }

        static PartInstance Find(CareerStatus cs, PartInstance wanted)
        {
            string sig = Sig(wanted), id = (string)G(wanted, "m_partId");
            PartInstance byPart = null;
            foreach (var p in All(cs))
            {
                if (Sig(p) == sig) return p;
                if (byPart == null && (string)G(p, "m_partId") == id) byPart = p;
            }
            return byPart;   // se nao achou igual, remove uma do mesmo tipo
        }

        static int Hash(CareerStatus cs)
        {
            unchecked { int h = 0; foreach (var p in All(cs)) h += Fnv(Sig(p)); return h; }
        }

        // ---------- montagem das mensagens ----------
        static byte[] MsgItem(byte type, PartInstance p)
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            w.Write(type); Write(w, p);
            return ms.ToArray();
        }

        static byte[] MsgSnapshot(CareerStatus cs)
        {
            var list = All(cs);
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            w.Write(SNAP); w.Write(list.Count);
            foreach (var p in list) Write(w, p);
            return ms.ToArray();
        }

        // ---------- ganchos chamados pelos patches ----------
        public static bool OnAdd(PartInstance part)
        {
            skipped = false;
            if (Applying || part == null || Net == null || !Net.Active || Net.IsHost) return true;
            if (!Synced || !Net.Rel.Connected) return true;
            if (Net.Rel.SendToHost(MsgItem(REQADD, part))) { skipped = true; EventsSent++; return false; }
            return true;
        }

        public static void AfterAdd(PartInstance part)
        {
            if (skipped) { skipped = false; return; }
            if (Applying || part == null || Net == null || !Net.Active || !Net.IsHost) return;
            Net.Rel.BroadcastToClients(MsgItem(ADD, part)); EventsSent++;
        }

        public static bool OnRemove(PartInstance part)
        {
            skipped = false;
            if (Applying || part == null || Net == null || !Net.Active || Net.IsHost) return true;
            if (!Synced || !Net.Rel.Connected) return true;
            if (Net.Rel.SendToHost(MsgItem(REQREMOVE, part))) { skipped = true; EventsSent++; return false; }
            return true;
        }

        public static void AfterRemove(PartInstance part)
        {
            if (skipped) { skipped = false; return; }
            if (Applying || part == null || Net == null || !Net.Active || !Net.IsHost) return;
            Net.Rel.BroadcastToClients(MsgItem(REMOVE, part)); EventsSent++;
        }

        // ---------- eventos de rede ----------
        public static void OnClientReady(int id)
        {
            if (Net != null && Net.IsHost) snapWaiting.Add(id);
        }

        public static void OnMessage(int from, byte[] data)
        {
            try
            {
                var r = new BinaryReader(new MemoryStream(data));
                byte type = r.ReadByte();
                if (Net == null || !Net.Active) return;

                if (Net.IsHost)
                {
                    if (type == REQADD)
                    {
                        PartInstance p = Read(r);
                        queue.Enqueue(delegate { var cs = Career(); if (cs == null) return; Applying = true; try { cs.AddItemToInventory(p); } finally { Applying = false; } Net.Rel.BroadcastToClients(MsgItem(ADD, p)); EventsApplied++; });
                    }
                    else if (type == REQREMOVE)
                    {
                        PartInstance want = Read(r); int who = from;
                        queue.Enqueue(delegate
                        {
                            var cs = Career(); if (cs == null) return;
                            var m = Find(cs, want);
                            if (m == null) { snapWaiting.Add(who); return; }   // cliente desatualizado: manda tudo de novo
                            Applying = true; try { cs.RemoveItemFromInventory(m); } finally { Applying = false; }
                            Net.Rel.BroadcastToClients(MsgItem(REMOVE, m)); EventsApplied++;
                        });
                    }
                    else if (type == REQSNAP) snapWaiting.Add(from);
                }
                else
                {
                    if (type == SNAP)
                    {
                        int n = r.ReadInt32(); var items = new List<PartInstance>();
                        for (int i = 0; i < n; i++) items.Add(Read(r));
                        queue.Enqueue(delegate
                        {
                            var cs = Career(); if (cs == null) return;
                            Applying = true;
                            try
                            {
                                foreach (var p in All(cs)) cs.RemoveItemFromInventory(p);
                                foreach (var p in items) cs.AddItemToInventory(p);
                            }
                            finally { Applying = false; }
                            Synced = true; badChk = 0; EventsApplied++;
                            if (Log != null) Log.LogInfo("Inventario do host recebido: " + items.Count + " itens");
                        });
                    }
                    else if (type == ADD)
                    {
                        PartInstance p = Read(r);
                        queue.Enqueue(delegate { var cs = Career(); if (cs == null) return; Applying = true; try { cs.AddItemToInventory(p); } finally { Applying = false; } EventsApplied++; });
                    }
                    else if (type == REMOVE)
                    {
                        PartInstance want = Read(r);
                        queue.Enqueue(delegate
                        {
                            var cs = Career(); if (cs == null) return;
                            var m = Find(cs, want); if (m == null) return;
                            Applying = true; try { cs.RemoveItemFromInventory(m); } finally { Applying = false; }
                            EventsApplied++;
                        });
                    }
                    else if (type == CHK)
                    {
                        int count = r.ReadInt32(); int hash = r.ReadInt32();
                        if (!Synced || queue.Count > 0) return;
                        var cs = Career(); if (cs == null) return;
                        if (All(cs).Count != count || Hash(cs) != hash)
                        {
                            badChk++;
                            if (badChk >= 2) { badChk = 0; Net.Rel.SendToHost(new byte[] { REQSNAP }); if (Log != null) Log.LogInfo("Inventario diferente do host: pedindo de novo"); }
                        }
                        else badChk = 0;
                    }
                }
            }
            catch (Exception e) { Info = "ERRO: " + e.GetType().Name + ": " + e.Message; if (Log != null) Log.LogError("InvSync.OnMessage: " + e); }
        }

        // ---------- laco principal ----------
        public static void Tick(float now)
        {
            if (Net == null || !Net.Active) return;
            var cs = Career();
            if (cs == null) return;       // ainda no menu

            try
            {
                int guard = 0;
                while (queue.Count > 0 && guard++ < 200) queue.Dequeue()();

                if (Net.IsHost)
                {
                    if (snapWaiting.Count > 0)
                    {
                        byte[] snap = MsgSnapshot(cs);
                        foreach (int id in snapWaiting) Net.Rel.SendToClient(id, snap);
                        snapWaiting.Clear();
                    }
                    if (now - lastChk > 3f && Net.Rel.ClientCount > 0)
                    {
                        lastChk = now;
                        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
                        w.Write(CHK); w.Write(All(cs).Count); w.Write(Hash(cs));
                        Net.Rel.BroadcastToClients(ms.ToArray());
                    }
                }
                if (now - lastCount > 1f) { lastCount = now; Count = All(cs).Count; }
            }
            catch (Exception e) { Applying = false; Info = "ERRO: " + e.GetType().Name + ": " + e.Message; if (Log != null) Log.LogError("InvSync.Tick: " + e); }
        }

        public static void Reset()
        {
            queue.Clear(); snapWaiting.Clear(); Synced = false; badChk = 0; EventsApplied = 0; EventsSent = 0; Info = ""; skipped = false;
        }
    }

    [HarmonyPatch(typeof(CareerStatus), "AddItemToInventory")]
    static class AddItemPatch
    {
        static bool Prefix(PartInstance part) { return InvSync.OnAdd(part); }
        static void Postfix(PartInstance part) { InvSync.AfterAdd(part); }
    }

    [HarmonyPatch(typeof(CareerStatus), "RemoveItemFromInventory")]
    static class RemoveItemPatch
    {
        static bool Prefix(PartInstance part) { return InvSync.OnRemove(part); }
        static void Postfix(PartInstance part) { InvSync.AfterRemove(part); }
    }
}
