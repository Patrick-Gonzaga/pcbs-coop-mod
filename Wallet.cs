using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PCBSCoop
{
    // Fase 2A: carteira compartilhada. O host manda no dinheiro e nos kudos.
    // Cliente: aplica na hora (otimista), avisa o host e depois adota o valor do host.
    public static class Wallet
    {
        public static NetSession Net;
        public static BepInEx.Logging.ManualLogSource Log;
        public static bool Applying;
        static float lastBroadcast;
        public static int LastCash, LastKudos;
        static FieldInfo fState = typeof(CareerStatus).GetField("m_state", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

        static CareerStatus Career() { try { return CareerStatus.Get(); } catch { return null; } }

        public static void OnLocal(byte kind, int amount, bool force)
        {
            if (Net == null || !Net.Active || Net.IsHost || Applying) return;
            Net.SendCashRequest(kind, amount, force, Time.realtimeSinceStartup);
        }

        public static void HostBroadcast()
        {
            if (Net == null || !Net.Active || !Net.IsHost) return;
            var cs = Career(); if (cs == null) return;
            LastCash = cs.GetCash(); LastKudos = cs.GetKudos();
            if (Net.ClientCount > 0) TxCount++;
            Net.BroadcastCash(LastCash, LastKudos);
        }

        // host: aplica o pedido de um amigo
        public static void ApplyRequest(int client, byte kind, int amount, bool force)
        {
            var cs = Career(); if (cs == null) return;
            Applying = true;
            try
            {
                if (kind == 0) cs.AddCash(amount);
                else if (kind == 1) cs.SpendCash(amount, force);
                else if (kind == 2) cs.AddKudos(amount);
                if (Log != null) Log.LogInfo("Pedido do amigo " + client + ": tipo " + kind + " valor " + amount);
            }
            catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; if (Log != null) Log.LogError("ApplyRequest: " + e); }
            finally { Applying = false; }
            HostBroadcast();
        }

        // cliente: guarda o valor do host; o jogo e atualizado em TryApply
        public static int RxCount;
        public static bool HasHost;
        static bool dirty; static int hostCash, hostKudos;
        public static string LastError = "";

        public static void ApplySet(int cash, int kudos)
        {
            RxCount++;
            hostCash = cash; hostKudos = kudos; dirty = true;
            LastCash = cash; LastKudos = kudos;
            if (!HasHost && Log != null) Log.LogInfo("Primeira carteira recebida do host: $" + cash + " rep " + kudos);
            HasHost = true;
        }

        // usa as proprias funcoes do jogo (AddCash/SpendCash/AddKudos), sem mexer em campos privados
        static void TryApply()
        {
            if (!dirty) return;
            var cs = Career(); if (cs == null) return;   // ainda no menu: tenta de novo depois
            dirty = false;
            Applying = true;
            try
            {
                int d = hostCash - cs.GetCash();
                if (d > 0) cs.AddCash(d); else if (d < 0) cs.SpendCash(-d, true);
                int k = hostKudos - cs.GetKudos();
                if (k != 0) cs.AddKudos(k);
                if (cs.GetCash() != hostCash || cs.GetKudos() != hostKudos)
                    LastError = "jogo nao aceitou: tem $" + cs.GetCash() + "/rep " + cs.GetKudos();
                else LastError = "";
                if ((d != 0 || k != 0) && Log != null) Log.LogInfo("Carteira ajustada ao host: $" + cs.GetCash() + " rep " + cs.GetKudos());
            }
            catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; if (Log != null) Log.LogError("TryApply: " + e); }
            finally { Applying = false; }
        }

        public static void Reset() { HasHost = false; dirty = false; RxCount = 0; TxCount = 0; LastError = ""; }
        public static int TxCount;

        public static void Tick(float now)
        {
            if (Net == null || !Net.Active) return;
            if (Net.IsHost)
            {
                if (now - lastBroadcast > 1f) { lastBroadcast = now; HostBroadcast(); }
            }
            else TryApply();
        }
    }

    [HarmonyPatch(typeof(CareerStatus), "AddCash")]
    static class AddCashPatch
    {
        static void Prefix(int amount) { Wallet.OnLocal(0, amount, false); }
        static void Postfix() { if (!Wallet.Applying) Wallet.HostBroadcast(); }
    }

    [HarmonyPatch(typeof(CareerStatus), "SpendCash")]
    static class SpendCashPatch
    {
        static void Prefix(int cash, bool force) { Wallet.OnLocal(1, cash, force); }
        static void Postfix() { if (!Wallet.Applying) Wallet.HostBroadcast(); }
    }

    [HarmonyPatch(typeof(CareerStatus), "AddKudos")]
    static class AddKudosPatch
    {
        static void Prefix(int kudos) { Wallet.OnLocal(2, kudos, false); }
        static void Postfix() { if (!Wallet.Applying) Wallet.HostBroadcast(); }
    }
}
