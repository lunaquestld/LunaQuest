// Sortie son et micro de Windows : SteamVR les change pour le jeu (micro du casque) et ne les remet jamais.
// LunaQuest les note avant le jeu et les rend après, même si SteamVR ou LunaQuest se sont arrêtés brutalement.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace LunaQuest
{
    class SoundDevice
    {
        public string Id, Name;

        // Câble virtuel qui sert de micro au casque : « CABLE Input », « CABLE In 16ch », « CABLE Output ».
        public bool IsCable { get { return Name.Contains("VB-Audio Virtual Cable"); } }

        // Même ordre que le pilote (alvr/audio) : vrais appareils, écrans, numérique, puis appareils virtuels.
        public int Rank
        {
            get
            {
                string n = Name.ToLowerInvariant();
                if (new[] { "virtual", "cable", "vb-audio", "voicemeeter", "steam streaming", "sonar", "wave link" }.Any(n.Contains)) return 3;
                if (new[] { "digital", "numérique", "spdif", "s/pdif", "optical", "optique" }.Any(n.Contains)) return 2;
                return new[] { "nvidia", "hdmi", "display", "amd high", "intel(r) audio" }.Any(n.Contains) ? 1 : 0;
            }
        }
    }

    // flow : 0 sorties, 1 micros. role : 0 général, 1 multimédia, 2 communications.
    interface ISoundSystem
    {
        List<SoundDevice> Active(int flow);
        string Default(int flow, int role);
        void SetDefault(string id, int role);
        bool IsMuted(string id);
        void Unmute(string id);
    }

    class SoundMemory
    {
        readonly string path;
        readonly ISoundSystem sound;
        readonly Action<string> log;

        public SoundMemory(string folder, ISoundSystem sound, Action<string> log)
        {
            path = Path.Combine(folder, "son.json");
            this.sound = sound;
            this.log = log;
        }

        // Ce qui est gardé sur le disque. Les clés sont « flow/role ».
        class State
        {
            public bool Pending { get; set; }                        // un jeu est en cours : à rendre
            public bool Cable { get; set; }                          // le câble virtuel est le micro du casque
            public Dictionary<string, string> Before { get; set; }   // les choix de Windows avant le jeu
            public Dictionary<string, string> Known { get; set; }    // derniers choix qui n'étaient pas le câble
            public List<string> Muted { get; set; }                  // sorties déjà coupées par le joueur
        }

        State Load()
        {
            State s = null;
            try { if (File.Exists(path)) s = new JavaScriptSerializer().Deserialize<State>(File.ReadAllText(path)); } catch { }
            s = s ?? new State();
            s.Before = s.Before ?? new Dictionary<string, string>();
            s.Known = s.Known ?? new Dictionary<string, string>();
            s.Muted = s.Muted ?? new List<string>();
            return s;
        }

        void Save(State s)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, new JavaScriptSerializer().Serialize(s), new UTF8Encoding(false));
        }

        // Juste avant de lancer SteamVR. `headsetMic` : le micro du casque passe par le câble virtuel. Sinon, un
        // câble choisi dans Windows l'est exprès (diffusion…) et reste un appareil comme les autres.
        public void Remember(bool headsetMic)
        {
            Restore(); // jeu précédent mal terminé
            try
            {
                var s = Load();
                s.Before.Clear();
                s.Cable = headsetMic;
                for (int flow = 0; flow < 2; flow++)
                {
                    var devices = sound.Active(flow);
                    for (int role = 0; role < 3; role++)
                    {
                        string id = sound.Default(flow, role), key = flow + "/" + role;
                        var device = devices.FirstOrDefault(d => d.Id == id);
                        if (device == null) continue;
                        s.Before[key] = id;
                        if (!s.Cable || !device.IsCable) s.Known[key] = id;
                    }
                    if (flow == 0) s.Muted = devices.Where(d => sound.IsMuted(d.Id)).Select(d => d.Id).ToList();
                }
                s.Pending = true;
                Save(s);
            }
            catch (Exception e) { log("Sortie son et micro non notés : " + e.Message); }
        }

        // SteamVR fermé. Sans effet s'il n'y a rien à rendre.
        public void Restore()
        {
            try
            {
                var s = Load();
                if (!s.Pending) return;
                var changed = new List<string>();
                for (int flow = 0; flow < 2; flow++)
                {
                    var devices = sound.Active(flow);
                    var best = devices.Where(d => !s.Cable || !d.IsCable).OrderBy(d => d.Rank).FirstOrDefault();
                    string general;
                    s.Before.TryGetValue(flow + "/0", out general);
                    for (int role = 0; role < 3; role++)
                    {
                        string before;
                        if (!s.Before.TryGetValue(flow + "/" + role, out before)) continue;
                        var now = devices.FirstOrDefault(d => d.Id == sound.Default(flow, role));
                        var was = devices.FirstOrDefault(d => d.Id == before);
                        bool wasCable = s.Cable && was != null && was.IsCable;
                        // Déjà sur le câble avant le jeu (reste d'un ancien jeu) : dernier vrai choix connu, sinon le meilleur appareil.
                        var target = wasCable ? Known(s, devices, flow + "/" + role) ?? Known(s, devices, flow + "/0") ?? best : was;
                        if (now == null || target == null || now.Id == target.Id) continue;
                        // Seulement ce que SteamVR a imposé : un choix fait par le joueur pendant le jeu est gardé.
                        bool imposed = (s.Cable && now.IsCable) || now.Id == general || (wasCable && best != null && now.Id == best.Id);
                        if (!imposed) continue;
                        sound.SetDefault(target.Id, role);
                        if (!changed.Contains(target.Name)) changed.Add(target.Name);
                    }
                    if (flow != 0) continue;
                    // Le pilote coupe la sortie pendant le jeu ; arrêté brutalement, il ne la rallume pas.
                    var used = new[] { general, sound.Default(0, 0), best == null ? null : best.Id };
                    foreach (var d in devices)
                        if (used.Contains(d.Id) && !s.Muted.Contains(d.Id) && sound.IsMuted(d.Id)) sound.Unmute(d.Id);
                }
                s.Pending = false;
                Save(s);
                if (changed.Count > 0) log("Son de Windows remis comme avant : " + string.Join(", ", changed.ToArray()) + ".");
            }
            catch (Exception e) { log("Sortie son et micro non remis : " + e.Message); }
        }

        static SoundDevice Known(State s, List<SoundDevice> devices, string key)
        {
            string id;
            return s.Known.TryGetValue(key, out id) ? devices.FirstOrDefault(d => d.Id == id) : null;
        }
    }

    // Windows lui-même (Core Audio). Changer l'appareil par défaut n'a pas d'interface officielle : c'est
    // IPolicyConfig, la même que le panneau Son de Windows et que SteamVR.
    class WindowsSound : ISoundSystem
    {
        public List<SoundDevice> Active(int flow)
        {
            var found = new List<SoundDevice>();
            IDeviceCollection all;
            Check(Devices().EnumAudioEndpoints(flow, 1, out all));
            int count;
            Check(all.GetCount(out count));
            for (int i = 0; i < count; i++)
            {
                IDevice device;
                string id;
                if (all.Item(i, out device) != 0 || device.GetId(out id) != 0) continue;
                found.Add(new SoundDevice { Id = id, Name = NameOf(device) });
            }
            return found;
        }

        public string Default(int flow, int role)
        {
            IDevice device;
            string id;
            return Devices().GetDefaultAudioEndpoint(flow, role, out device) == 0 && device.GetId(out id) == 0 ? id : null;
        }

        public void SetDefault(string id, int role) { Check(((IPolicyConfig)new PolicyConfig()).SetDefaultEndpoint(id, role)); }

        public bool IsMuted(string id)
        {
            bool muted;
            return Volume(id).GetMute(out muted) == 0 && muted;
        }

        public void Unmute(string id)
        {
            var context = Guid.Empty;
            Check(Volume(id).SetMute(false, ref context));
        }

        static IEndpointVolume Volume(string id)
        {
            IDevice device;
            Check(Devices().GetDevice(id, out device));
            var iid = typeof(IEndpointVolume).GUID;
            object volume;
            Check(device.Activate(ref iid, 23, IntPtr.Zero, out volume));
            return (IEndpointVolume)volume;
        }

        static string NameOf(IDevice device)
        {
            IPropertyStore store;
            if (device.OpenPropertyStore(0, out store) != 0) return "";
            var key = new PropertyKey { Set = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 }; // PKEY_Device_FriendlyName
            PropVariant value;
            if (store.GetValue(ref key, out value) != 0) return "";
            try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : ""; }
            finally { PropVariantClear(ref value); }
        }

        static IDeviceEnumerator Devices() { return (IDeviceEnumerator)new DeviceEnumerator(); }
        static void Check(int hr) { if (hr != 0) Marshal.ThrowExceptionForHR(hr); }

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant value);

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey { public Guid Set; public int Id; }

        [StructLayout(LayoutKind.Sequential)]
        struct PropVariant { public short Type; short r1, r2, r3; public IntPtr Pointer; IntPtr more; }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class DeviceEnumerator { }

        [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
        class PolicyConfig { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDeviceCollection
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int Item(int index, out IDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
            [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetAt(int index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out int count);
            [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
            [PreserveSig] int GetMasterVolumeLevel(out float level);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(int channel, float level, ref Guid context);
            [PreserveSig] int SetChannelVolumeLevelScalar(int channel, float level, ref Guid context);
            [PreserveSig] int GetChannelVolumeLevel(int channel, out float level);
            [PreserveSig] int GetChannelVolumeLevelScalar(int channel, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPolicyConfig
        {
            [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
            [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
            [PreserveSig] int ResetDeviceFormat(IntPtr a);
            [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
            [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
            [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
            [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
            [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
            [PreserveSig] int GetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
            [PreserveSig] int SetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
            [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        }
    }
}
