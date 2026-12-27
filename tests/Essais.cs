// Essais automatiques sans casque (tests\essais.ps1) : son de Windows et réglages de SteamVR.
using System;
using System.Collections.Generic;
using System.IO;
using LunaQuest;

static class Essais
{
    static int failed;

    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine((ok ? "ok     " : "ÉCHEC  ") + name + (detail == "" ? "" : "  (" + detail + ")"));
        if (!ok) failed++;
    }

    static void Settings()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lunaquest-essai-" + Guid.NewGuid().ToString("N"));
        try
        {
            string config = Path.Combine(folder, "config");
            Directory.CreateDirectory(config);
            string settings = Path.Combine(config, "steamvr.vrsettings"), stamp = Path.Combine(config, "vrserver_crash_timestamp.txt");
            var steam = new SteamVrSettings(folder);
            Check("pas encore de réglages : rien n'est créé", !steam.ClearSafeMode() && steam.OpensWithTrackers && !File.Exists(settings));

            const string original = "{\"driver_alvr_server\":{\"enable\":true},\"driver_standable\":{\"enable\":true},\"steamvr\":{\"supersampleScale\":1}}";
            File.WriteAllText(stamp, "1798284177 1796954977 3");
            File.WriteAllText(settings, original.Replace("{\"enable\":true}", "{\"blocked_by_safe_mode\":true,\"enable\":true}"));
            Check("mode sans échec levé pour tous les pilotes", steam.ClearSafeMode() && !File.Exists(stamp) && File.ReadAllText(settings) == original, File.ReadAllText(settings));
            Check("mode sans échec : rien à lever", !steam.ClearSafeMode() && File.ReadAllText(settings) == original);

            steam.OpensWithTrackers = false;
            Check("ouverture par les trackers bloquée", !steam.OpensWithTrackers && File.ReadAllText(settings).Contains("\"power\":{\"autoLaunchSteamVROnButtonPress\":false}"));
            steam.OpensWithTrackers = true;
            Check("ouverture par les trackers rendue", File.ReadAllText(settings) == original);

            Check("sans journal : plantage normal", !steam.CrashedWhileClosing());
            Check("plantage à la fermeture reconnu", SteamVrSettings.CrashedWhileClosing("a startup with PID=1\nVR server shutting down\nstandable: Shutting Down"));
            Check("plantage en jeu reconnu", !SteamVrSettings.CrashedWhileClosing("VR server shutting down\na startup with PID=2\nstandable: ok"));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    // Windows imaginaire : les appareils du joueur et les choix par défaut.
    class FakeSound : ISoundSystem
    {
        public readonly List<SoundDevice>[] Devices = { new List<SoundDevice>(), new List<SoundDevice>() };
        public readonly string[,] Choice = new string[2, 3];
        public readonly HashSet<string> Mutes = new HashSet<string>();
        public FakeSound()
        {
            Add(0, "cable-in", "CABLE Input (VB-Audio Virtual Cable)"); Add(0, "ecran", "Mi Monitor (NVIDIA High Definition Audio)");
            Add(0, "fifine", "Haut-parleurs (fifine SC3)"); Add(0, "denon", "DENON-AVAMP (NVIDIA High Definition Audio)"); Add(0, "casque", "Casque (USB Audio)");
            Add(1, "cable-out", "CABLE Output (VB-Audio Virtual Cable)"); Add(1, "micro-vd", "Microphone (Virtual Desktop Audio)"); Add(1, "micro", "Microphone (fifine SC3)");
        }
        void Add(int flow, string id, string name) { Devices[flow].Add(new SoundDevice { Id = id, Name = name }); }
        public void Set(int flow, string general, string comm) { Choice[flow, 0] = Choice[flow, 1] = general; Choice[flow, 2] = comm; }
        public string All(int flow) { return Choice[flow, 0] + "," + Choice[flow, 1] + "," + Choice[flow, 2]; }
        public List<SoundDevice> Active(int flow) { return Devices[flow]; }
        public string Default(int flow, int role) { return Choice[flow, role]; }
        public void SetDefault(string id, int role) { Choice[Devices[0].Exists(d => d.Id == id) ? 0 : 1, role] = id; }
        public bool IsMuted(string id) { return Mutes.Contains(id); }
        public void Unmute(string id) { Mutes.Remove(id); }
    }

    static void Sound()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lunaquest-son-" + Guid.NewGuid().ToString("N"));
        try
        {
            var w = new FakeSound();
            Func<SoundMemory> memory = () => new SoundMemory(folder, w, delegate { });

            // Cas normal : SteamVR prend le micro du casque, et la même sortie pour les communications.
            w.Set(0, "denon", "casque"); w.Set(1, "micro", "micro-vd"); w.Mutes.Add("ecran");
            memory().Remember(true);
            w.Set(0, "denon", "denon"); w.Set(1, "cable-out", "cable-out"); w.Mutes.Add("denon");
            memory().Restore(); // nouvel objet : comme après un redémarrage de LunaQuest en plein jeu
            Check("son : sortie et micro rendus après le jeu", w.All(0) == "denon,denon,casque" && w.All(1) == "micro,micro,micro-vd", w.All(0) + " / " + w.All(1));
            Check("son : sortie rallumée, celle du joueur reste coupée", !w.IsMuted("denon") && w.IsMuted("ecran"));
            w.Set(1, "cable-out", "cable-out");
            memory().Restore();
            Check("son : rendu une seule fois", w.All(1) == "cable-out,cable-out,cable-out");

            // Windows bloqué sur le câble avant le jeu : les derniers vrais choix connus reviennent.
            w.Set(0, "cable-in", "cable-in");
            memory().Remember(true);
            w.Set(0, "fifine", "fifine");
            memory().Restore();
            Check("son : câble remplacé par les choix habituels", w.All(0) == "denon,denon,casque" && w.All(1) == "micro,micro,micro-vd", w.All(0) + " / " + w.All(1));

            // Appareil éteint : on ne force rien.
            w.Set(0, "cable-in", "cable-in");
            memory().Remember(true);
            w.Set(0, "fifine", "fifine");
            w.Devices[0].RemoveAll(d => d.Id == "denon" || d.Id == "casque");
            memory().Restore();
            Check("son : ampli éteint, les haut-parleurs restent", w.All(0) == "fifine,fifine,fifine", w.All(0));

            // Choix fait par le joueur pendant le jeu.
            memory().Remember(true);
            w.Set(0, "ecran", "ecran");
            memory().Restore();
            Check("son : choix fait en jeu gardé", w.All(0) == "ecran,ecran,ecran", w.All(0));

            // Première fois, sans rien de connu : le meilleur vrai appareil.
            Directory.Delete(folder, true);
            w.Set(0, "ecran", "cable-in"); w.Set(1, "cable-out", "cable-out");
            memory().Remember(true);
            memory().Restore();
            Check("son : première fois, vrai micro choisi", w.All(0) == "ecran,ecran,ecran" && w.All(1) == "micro,micro,micro", w.All(0) + " / " + w.All(1));

            // Micro du casque coupé : le câble choisi dans Windows l'est exprès.
            w.Set(0, "cable-in", "cable-in"); w.Set(1, "cable-out", "cable-out");
            memory().Remember(false);
            memory().Restore();
            Check("son : câble gardé si le micro du casque est coupé", w.All(0) == "cable-in,cable-in,cable-in" && w.All(1) == "cable-out,cable-out,cable-out");

            // Fichier abîmé.
            File.WriteAllText(Path.Combine(folder, "son.json"), "{abîmé");
            memory().Restore(); memory().Remember(true);
            Check("son : fichier abîmé sans conséquence", File.ReadAllText(Path.Combine(folder, "son.json")).Contains("\"Pending\":true"));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    // Windows pour de vrai : rôle « communications » du micro seulement, changé puis remis (un instant, sans bruit).
    static void RealSound()
    {
        var w = new WindowsSound();
        for (int flow = 0; flow < 2; flow++)
            foreach (var d in w.Active(flow))
                Console.WriteLine((flow == 0 ? "sortie " : "micro  ") + d.Rank + (d.IsCable ? " câble " : "       ") + (w.IsMuted(d.Id) ? "muet  " : "      ") + d.Name
                    + (w.Default(flow, 0) == d.Id ? "  [général]" : "") + (w.Default(flow, 1) == d.Id ? "  [multimédia]" : "") + (w.Default(flow, 2) == d.Id ? "  [communications]" : ""));
        string before = w.Default(1, 2);
        var other = w.Active(1).Find(d => d.Id != before);
        if (other == null) return;
        try { w.SetDefault(other.Id, 2); Check("Windows : micro changé", w.Default(1, 2) == other.Id, other.Name); }
        finally { w.SetDefault(before, 2); }
        Check("Windows : micro remis", w.Default(1, 2) == before);
    }

    static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Settings();
        Sound();
        if (args.Length == 1 && args[0] == "--son") RealSound();
        Console.WriteLine(failed == 0 ? "Tout est bon." : failed + " échec(s).");
        return failed;
    }
}
