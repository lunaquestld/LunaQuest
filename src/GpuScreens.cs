using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LunaQuest
{
    // Capture des écrans par la carte graphique (DXGI Desktop Duplication), comme Virtual Desktop :
    // l'image ne passe jamais par le processeur, elle va de Windows à SteamVR en pleine résolution,
    // à la fréquence de l'écran. Appels COM faits à la main (position dans la table de fonctions),
    // pour ne dépendre d'aucune bibliothèque.
    sealed class GpuScreens : IDisposable
    {
        public sealed class Monitor
        {
            public string Name;                    // \\.\DISPLAY1
            public int Left, Top, Width, Height;   // position sur le bureau Windows, en pixels réels
            public int Rotation;                   // 1 normal, 2 = 90°, 3 = 180°, 4 = 270°
            public bool Primary { get { return Left == 0 && Top == 0; } }
            public IntPtr Texture;                 // ID3D11Texture2D partageable, envoyé tel quel à SteamVR
            public int TexWidth, TexHeight;
            public bool Fresh;                     // nouvelle image depuis le dernier envoi
            internal IntPtr Output1, Duplication;
            internal bool NeedFirst;
        }

        public readonly List<Monitor> Monitors = new List<Monitor>();
        IntPtr device, context;

        // ---------------------------------------------------------------- COM à la main

        static Guid IID_Factory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        static Guid IID_Output1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        static Guid IID_Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        const int WaitTimeout = unchecked((int)0x887A0027), AccessLost = unchecked((int)0x887A0026);

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint levelCount,
            uint sdkVersion, out IntPtr device, out int level, out IntPtr context);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public int Left, Top, Right, Bottom, Attached, Rotation;
            public IntPtr Monitor;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct DuplDesc { public uint Width, Height, RateNum, RateDen, Format, Scanline, Scaling, Rotation, InSystemMemory; }
        [StructLayout(LayoutKind.Sequential)]
        struct FrameInfo
        {
            public long LastPresentTime, LastMouseUpdateTime;
            public uint AccumulatedFrames;
            public int RectsCoalesced, ProtectedContentMaskedOut, PointerX, PointerY, PointerVisible;
            public uint TotalMetadataBufferSize, PointerShapeBufferSize;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Tex2DDesc { public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags; }
        [StructLayout(LayoutKind.Sequential)]
        struct Mapped { public IntPtr Data; public uint RowPitch, DepthPitch; }

        delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr obj);
        delegate uint ReleaseFn(IntPtr self);
        delegate int EnumFn(IntPtr self, uint index, out IntPtr item);
        delegate int OutputGetDescFn(IntPtr self, out OutputDesc desc);
        delegate int DuplicateOutputFn(IntPtr self, IntPtr device, out IntPtr duplication);
        delegate int DuplGetDescFn(IntPtr self, out DuplDesc desc);
        delegate int AcquireFn(IntPtr self, uint timeoutMs, out FrameInfo info, out IntPtr resource);
        delegate int ReleaseFrameFn(IntPtr self);
        delegate int CreateTexture2DFn(IntPtr self, ref Tex2DDesc desc, IntPtr initial, out IntPtr texture);
        delegate void CopyResourceFn(IntPtr self, IntPtr dst, IntPtr src);
        delegate void FlushFn(IntPtr self);
        delegate int MapFn(IntPtr self, IntPtr resource, uint sub, int type, uint flags, out Mapped mapped);
        delegate void UnmapFn(IntPtr self, IntPtr resource, uint sub);

        static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(obj);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, slot * IntPtr.Size), typeof(T)) as T;
        }
        static void Release(ref IntPtr obj)
        {
            if (obj != IntPtr.Zero) Fn<ReleaseFn>(obj, 2)(obj);
            obj = IntPtr.Zero;
        }
        static IntPtr Query(IntPtr obj, Guid iid)
        {
            IntPtr result;
            return Fn<QueryInterfaceFn>(obj, 0)(obj, ref iid, out result) == 0 ? result : IntPtr.Zero;
        }

        // ---------------------------------------------------------------- Ouverture

        // adapterIndex : carte graphique utilisée par SteamVR (les textures doivent y vivre).
        public static GpuScreens Open(int adapterIndex, out string error)
        {
            var s = new GpuScreens();
            error = s.Init(Math.Max(0, adapterIndex));
            if (error == null && s.Monitors.Count > 0) return s;
            if (error == null) error = "aucun écran branché sur la carte graphique de SteamVR.";
            s.Dispose();
            return null;
        }

        string Init(int adapterIndex)
        {
            IntPtr factory, adapter = IntPtr.Zero;
            if (CreateDXGIFactory1(ref IID_Factory1, out factory) != 0) return "DXGI indisponible.";
            try
            {
                if (Fn<EnumFn>(factory, 12)(factory, (uint)adapterIndex, out adapter) != 0) return "carte graphique introuvable.";
                int level;
                // 0x20 : BGRA_SUPPORT ; type de pilote « inconnu » car la carte est imposée.
                int hr = D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out level, out context);
                if (hr != 0) return "Direct3D 11 indisponible (0x" + hr.ToString("X8") + ").";
                for (uint i = 0; ; i++)
                {
                    IntPtr output;
                    if (Fn<EnumFn>(adapter, 7)(adapter, i, out output) != 0) break;
                    OutputDesc d;
                    if (Fn<OutputGetDescFn>(output, 7)(output, out d) == 0 && d.Attached != 0)
                    {
                        IntPtr o1 = Query(output, IID_Output1);
                        if (o1 != IntPtr.Zero)
                            Monitors.Add(new Monitor
                            {
                                Name = d.DeviceName, Left = d.Left, Top = d.Top, Width = d.Right - d.Left, Height = d.Bottom - d.Top,
                                Rotation = d.Rotation, Output1 = o1
                            });
                    }
                    Release(ref output);
                }
                Monitors.Sort((a, b) => a.Left != b.Left ? a.Left.CompareTo(b.Left) : a.Top.CompareTo(b.Top));
                return null;
            }
            finally { Release(ref adapter); Release(ref factory); }
        }

        // ---------------------------------------------------------------- Capture

        // Récupère la dernière image de chaque écran (sans attendre) ; renvoie le nombre d'écrans mis à jour.
        public int Update()
        {
            int updated = 0;
            foreach (var m in Monitors)
            {
                if (m.Duplication == IntPtr.Zero && !StartDuplication(m)) continue;
                FrameInfo info;
                IntPtr resource;
                int hr = Fn<AcquireFn>(m.Duplication, 8)(m.Duplication, 0, out info, out resource);
                if (hr == WaitTimeout) continue;
                if (hr != 0)
                {
                    // Écran sécurisé (UAC), changement de résolution, jeu plein écran exclusif… : on repart à zéro.
                    if (hr == AccessLost) StopDuplication(m);
                    continue;
                }
                try
                {
                    // LastPresentTime à 0 : seule la souris a bougé, l'image n'a pas changé.
                    if (info.LastPresentTime != 0 || m.NeedFirst)
                    {
                        m.NeedFirst = false;
                        IntPtr tex = Query(resource, IID_Texture2D);
                        if (tex != IntPtr.Zero)
                        {
                            Fn<CopyResourceFn>(context, 47)(context, m.Texture, tex);
                            Release(ref tex);
                            m.Fresh = true;
                            updated++;
                        }
                    }
                }
                finally
                {
                    Release(ref resource);
                    Fn<ReleaseFrameFn>(m.Duplication, 14)(m.Duplication);
                }
            }
            if (updated > 0) Fn<FlushFn>(context, 111)(context);
            return updated;
        }

        bool StartDuplication(Monitor m)
        {
            IntPtr dup;
            if (Fn<DuplicateOutputFn>(m.Output1, 22)(m.Output1, device, out dup) != 0) return false;
            DuplDesc d;
            Fn<DuplGetDescFn>(dup, 7)(dup, out d);
            if (m.Texture == IntPtr.Zero || m.TexWidth != d.Width || m.TexHeight != d.Height)
            {
                Release(ref m.Texture);
                // Même format que le bureau (BGRA 8 bits), lisible par SteamVR (SHADER_RESOURCE) et partageable (MISC_SHARED).
                var desc = new Tex2DDesc { Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1, Format = 87, SampleCount = 1, BindFlags = 0x8, MiscFlags = 0x2 };
                IntPtr tex;
                if (Fn<CreateTexture2DFn>(device, 5)(device, ref desc, IntPtr.Zero, out tex) != 0) { Release(ref dup); return false; }
                m.Texture = tex;
                m.TexWidth = (int)d.Width;
                m.TexHeight = (int)d.Height;
            }
            m.Duplication = dup;
            m.NeedFirst = true;
            return true;
        }

        void StopDuplication(Monitor m) { Release(ref m.Duplication); }

        // Coupe la capture (écrans masqués) sans fermer le reste.
        public void Pause() { foreach (var m in Monitors) StopDuplication(m); }

        // Diagnostic : valeur BGRA d'un pixel de la dernière image (lecture lente, pour les tests seulement).
        public uint ReadPixel(Monitor m, int x, int y)
        {
            var desc = new Tex2DDesc { Width = (uint)m.TexWidth, Height = (uint)m.TexHeight, MipLevels = 1, ArraySize = 1, Format = 87, SampleCount = 1, Usage = 3, CpuAccess = 0x20000 };
            IntPtr staging;
            if (Fn<CreateTexture2DFn>(device, 5)(device, ref desc, IntPtr.Zero, out staging) != 0) return 0;
            try
            {
                Fn<CopyResourceFn>(context, 47)(context, staging, m.Texture);
                Mapped mapped;
                if (Fn<MapFn>(context, 14)(context, staging, 0, 1, 0, out mapped) != 0) return 0;
                uint v = (uint)Marshal.ReadInt32(mapped.Data, (int)(y * mapped.RowPitch + x * 4));
                Fn<UnmapFn>(context, 15)(context, staging, 0);
                return v;
            }
            finally { Release(ref staging); }
        }

        public void Dispose()
        {
            foreach (var m in Monitors)
            {
                Release(ref m.Duplication);
                Release(ref m.Texture);
                Release(ref m.Output1);
            }
            Monitors.Clear();
            Release(ref context);
            Release(ref device);
        }
    }
}
