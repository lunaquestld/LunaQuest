// Réglages de SteamVR touchés par LunaQuest, repris de SunQuest :
// - mode sans échec : après un plantage, SteamVR bloque tous les pilotes ajoutés ;
// - ouverture de SteamVR quand on allume un tracker ou une manette Vive ;
// - plantage à la fermeture (Standable), à ne pas confondre avec un plantage en jeu.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace LunaQuest
{
    class SteamVrSettings
    {
        const string AutoLaunch = "autoLaunchSteamVROnButtonPress";
        readonly string settingsPath, crashStampPath, journalPath;

        public SteamVrSettings() : this(SteamFolder()) { }

        public SteamVrSettings(string steam)
        {
            settingsPath = Path.Combine(steam, "config", "steamvr.vrsettings");
            crashStampPath = Path.Combine(steam, "config", "vrserver_crash_timestamp.txt");
            journalPath = Path.Combine(steam, "logs", "vrserver.txt");
        }

        static string SteamFolder()
        {
            string steam = null;
            try { steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string; } catch { }
            if (string.IsNullOrEmpty(steam)) steam = Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\Steam");
            return steam.Replace('/', '\\');
        }

        static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }; }

        // null si SteamVR n'a pas encore de fichier de réglages.
        Dictionary<string, object> Read()
        {
            if (!File.Exists(settingsPath)) return null;
            return Json().DeserializeObject(File.ReadAllText(settingsPath)) as Dictionary<string, object>;
        }

        void Write(Dictionary<string, object> root)
        {
            File.Copy(settingsPath, settingsPath + ".lunaquest.bak", true);
            File.WriteAllText(settingsPath, Json().Serialize(root), new UTF8Encoding(false));
        }

        // Après un plantage, SteamVR repart en « mode sans échec » : il bloque tous les pilotes ajoutés (ALVR, Standable,
        // Space Calibrator) et ne trouve plus de casque. Il faut lever les blocages, et aussi oublier l'heure du plantage,
        // sinon il les remet au démarrage suivant. Renvoie true si c'était bloqué. À faire SteamVR fermé.
        public bool ClearSafeMode()
        {
            if (File.Exists(crashStampPath)) File.Delete(crashStampPath);
            var root = Read();
            if (root == null) return false;
            bool blocked = false;
            foreach (var kv in root)
            {
                var section = kv.Value as Dictionary<string, object>;
                if (kv.Key.StartsWith("driver_") && section != null) blocked |= section.Remove("blocked_by_safe_mode");
            }
            if (blocked) Write(root);
            return blocked;
        }

        // SteamVR s'ouvre tout seul quand on allume un tracker ou une manette Vive (son réglage d'origine).
        // À changer SteamVR fermé, sinon il réécrit son fichier.
        public bool OpensWithTrackers
        {
            get
            {
                object o, value;
                var root = Read();
                var power = root != null && root.TryGetValue("power", out o) ? o as Dictionary<string, object> : null;
                return power == null || !power.TryGetValue(AutoLaunch, out value) || !false.Equals(value);
            }
            set
            {
                object o;
                var root = Read();
                if (root == null) return;
                var power = root.TryGetValue("power", out o) ? o as Dictionary<string, object> : null;
                if (power == null) root["power"] = power = new Dictionary<string, object>();
                if (value) power.Remove(AutoLaunch); else power[AutoLaunch] = false;
                if (power.Count == 0) root.Remove("power");
                Write(root);
            }
        }

        // SteamVR était-il déjà en train de se fermer ? Standable y plante à chaque fois, sans conséquence pour le jeu.
        public bool CrashedWhileClosing()
        {
            try
            {
                using (var f = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    f.Seek(Math.Max(0, f.Length - 256 * 1024), SeekOrigin.Begin);
                    using (var r = new StreamReader(f, Encoding.UTF8)) return CrashedWhileClosing(r.ReadToEnd());
                }
            }
            catch { return false; }
        }

        public static bool CrashedWhileClosing(string journal)
        {
            return journal.LastIndexOf("VR server shutting down", StringComparison.Ordinal) > journal.LastIndexOf(" startup with PID=", StringComparison.Ordinal);
        }
    }
}
