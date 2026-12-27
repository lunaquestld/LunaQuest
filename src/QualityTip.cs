// Bulles d'aide des réglages de qualité (page Réglages ALVR) : au survol d'un réglage, un aperçu zoomé montre
// ce qu'il change à l'image, avec une explication et les cartes graphiques conseillées.
// Les aperçus sont calculés : une même scène est réduite puis agrandie (résolution) ou vraiment compressée (débit, codec).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Management;
using System.Windows.Forms;

namespace LunaQuest
{
    enum QualityKind { Fps, Bitrate, Codec, Resolution, Foveation }

    class QualityTip : Control
    {
        class Level
        {
            public string Name, Text;
            public string[] Cards;
            public Bitmap Picture;
        }

        const int TipWidth = 508, Pad = 16, Gap = 10, PictureHeight = 124;

        QualityKind kind;
        string title, intro, advice;
        readonly List<Level> levels = new List<Level>();
        int active;

        Control target;
        Func<int> current;
        readonly Timer timer = new Timer { Interval = 120 };
        int ticks;
        internal static new Func<Point> MousePosition = () => Cursor.Position; // remplacé dans les tests
        bool stale;

        public QualityTip()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Visible = false;
            Width = TipWidth;
            timer.Tick += delegate { Tick(); };
        }

        // Montre la bulle quand la souris reste sur « control ». « value » donne le choix à illustrer
        // (position dans la liste, débit en Mbit/s, ou 0 / 1 pour un interrupteur).
        public void Attach(Control control, Control anchor, QualityKind what, Func<int> value)
        {
            control.MouseEnter += delegate
            {
                if (target == anchor && Visible) return;
                Visible = false;
                target = anchor; kind = what; current = value; ticks = 0; stale = true;
                timer.Start();
            };
        }

        // Le choix survolé ou la valeur a changé.
        public void Changed(Control anchor) { if (target == anchor) stale = true; }

        void Tick()
        {
            var form = FindForm();
            if (target == null || form == null) { timer.Stop(); return; }
            // La souris est-elle toujours sur le réglage (ou son titre, juste au-dessus) ?
            var zone = new Rectangle(target.Left, target.Top - 28, target.Width, target.Height + 28);
            bool over = target.Visible && zone.Contains(form.PointToClient(MousePosition()));
            if (!over) { timer.Stop(); target = null; Visible = false; return; }
            if (++ticks < 3 || !stale) return;
            Display(target, kind, current());
        }

        internal void Display(Control anchor, QualityKind what, int value)
        {
            stale = false;
            kind = what;
            Fill(value);
            using (var probe = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(probe)) Height = Compose(g, false);
            var area = Parent.ClientSize;
            int x = anchor.Right + 14 + Width <= area.Width - 8 ? anchor.Right + 14 : anchor.Left - 14 - Width;
            int y = anchor.Top + anchor.Height / 2 - Height / 2;
            Location = new Point(x, Math.Max(10, Math.Min(area.Height - 10 - Height, y)));
            Visible = true;
            BringToFront();
            Invalidate();
        }

        // ---------------------------------------------------------------- Textes

        static readonly string[] FpsNames = { "72", "80", "90", "120" };
        static readonly string[] CodecNames = { "H.264", "HEVC", "AV1" };
        static readonly int[] Widths = { 1680, 2064, 2448, 2880, 3264, 3840 };

        static readonly string[][] ResolutionCards =
        {
            new[] { "GTX 1660 Super", "RTX 2060", "RX 5600 XT" },
            new[] { "RTX 3060", "RTX 4060", "RX 6600 XT" },
            new[] { "RTX 3070", "RTX 4060 Ti", "RX 6700 XT" },
            new[] { "RTX 3080", "RTX 4070", "RX 7800 XT" },
            new[] { "RTX 4070 Ti", "RTX 5070 Ti", "RX 7900 XT" },
            new[] { "RTX 4090", "RTX 5090" }
        };
        static readonly string[] ResolutionTexts =
        {
            "Flou, textes durs à lire.", "Correct : autant de pixels que l'écran du Quest 3.", "Plus net, bords plus propres.",
            "Très net, bords lisses.", "Détails fins, très lourd.", "Le maximum, très lourd."
        };
        static readonly string[][] FpsCards =
        {
            new[] { "GTX 1660 Super", "RTX 2060", "RX 5600 XT" },
            new[] { "RTX 3060", "RTX 4060", "RX 6600 XT" },
            new[] { "RTX 3070", "RTX 4060 Ti", "RX 6700 XT" },
            new[] { "RTX 4070 Ti", "RTX 5070 Ti", "RX 7900 XT" }
        };
        static readonly string[] FpsTexts =
        {
            "Mouvements un peu saccadés.", "Correct pour la plupart des jeux.", "Fluide : le bon équilibre.", "Très fluide, idéal en jeu rapide."
        };

        void Fill(int value)
        {
            levels.Clear();
            advice = null;
            int tier = Gpu.Tier;
            switch (kind)
            {
                case QualityKind.Fps:
                {
                    title = "Images par seconde";
                    intro = "Plus il y a d'images, plus un geste rapide paraît fluide. Voici les images reçues pendant un même coup de sabre.";
                    int mid = value == 1 ? 1 : 2;
                    foreach (int i in new[] { 0, mid, 3 })
                        levels.Add(new Level { Name = FpsNames[i] + " Hz", Text = FpsTexts[i], Cards = FpsCards[i], Picture = FpsPicture(int.Parse(FpsNames[i])) });
                    active = value == 0 ? 0 : value == 3 ? 2 : 1;
                    if (tier >= 0) advice = FpsNames[new[] { 0, 1, 2, 2, 3, 3 }[tier]] + " Hz";
                    break;
                }
                case QualityKind.Resolution:
                {
                    title = "Résolution par œil";
                    intro = "Le nombre de pixels calculés pour chaque œil. C'est le réglage qui demande le plus à la carte graphique.";
                    int slot = Math.Max(0, value) / 2;
                    int[] shown = { 0, 2, 5 };
                    if (value >= 0) shown[slot] = value;
                    foreach (int i in shown)
                        levels.Add(new Level { Name = Widths[i] + " px", Text = ResolutionTexts[i], Cards = ResolutionCards[i], Picture = ResolutionPicture(Widths[i]) });
                    active = value < 0 ? -1 : slot;
                    if (tier >= 0) advice = Widths[tier] + " px";
                    break;
                }
                case QualityKind.Bitrate:
                {
                    title = "Débit vidéo";
                    intro = "La quantité de données envoyée au casque chaque seconde. Trop bas, des carrés apparaissent dans les détails et les mouvements.";
                    levels.Add(new Level { Name = "50 Mbit/s", Text = "Carrés visibles, détails effacés. Seulement si le câble est lent.", Cards = new[] { "Câble USB 2.0" }, Picture = CompressedPicture(9) });
                    levels.Add(new Level { Name = "120 Mbit/s", Text = "Image propre, quelques traces autour des détails.", Cards = new[] { "Quest 2, Quest Pro", "Câble USB 3" }, Picture = CompressedPicture(48) });
                    levels.Add(new Level { Name = "200 Mbit/s", Text = "Presque comme l'original. Plus haut, le casque peut saccader.", Cards = new[] { "Quest 3, Quest 3S", "Câble USB 3" }, Picture = CompressedPicture(93) });
                    active = value < 85 ? 0 : value < 160 ? 1 : 2;
                    break;
                }
                case QualityKind.Codec:
                {
                    title = "Codec vidéo";
                    intro = "La façon de compresser l'image. Au même débit, un codec récent garde plus de détails.";
                    levels.Add(new Level { Name = "H.264", Text = "Simple à lire pour le casque, mais demande plus de débit et limite la résolution.", Cards = new[] { "GTX 1060", "RX 580", "ou mieux" }, Picture = CompressedPicture(20) });
                    levels.Add(new Level { Name = "HEVC", Text = "Le bon choix pour presque tout le monde.", Cards = new[] { "GTX 1660", "RX 5600 XT", "ou mieux" }, Picture = CompressedPicture(48) });
                    levels.Add(new Level { Name = "AV1", Text = "Le plus propre. Quest 3 ou 3S obligatoire.", Cards = new[] { "RTX 4060", "RX 7600", "ou mieux" }, Picture = CompressedPicture(75) });
                    active = value;
                    if (Gpu.Name != null) advice = Gpu.HasAv1 ? "HEVC ou AV1" : "HEVC";
                    break;
                }
                case QualityKind.Foveation:
                {
                    title = "Fovéation";
                    intro = "Le centre de l'image reste net, les bords sont envoyés avec moins de détails. On le voit surtout en bougeant les yeux sans tourner la tête.";
                    levels.Add(new Level { Name = "Désactivée", Text = "Net partout. Conseillé avec un câble USB 3.", Cards = new[] { "RTX 3060 · RX 6600 XT", "ou mieux" }, Picture = FoveationPicture(false) });
                    levels.Add(new Level { Name = "Activée", Text = "Bords flous, mais vidéo plus légère à envoyer.", Cards = new[] { "GTX 1660 · RTX 2060", "ou câble USB 2.0" }, Picture = FoveationPicture(true) });
                    active = value;
                    if (tier >= 0) advice = tier >= 1 ? "désactivée" : "activée";
                    break;
                }
            }
        }

        // ---------------------------------------------------------------- Dessin

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Field);
            Compose(g, true);
        }

        // Mesure la hauteur (draw = false) ou dessine.
        int Compose(Graphics g, bool draw)
        {
            Theme.Smooth(g);
            int inner = TipWidth - 2 * Pad, y = 14;
            if (draw)
            {
                using (var pen = new Pen(Theme.Alpha(Theme.MapleSoft, 110), 1f)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                using (var b = new SolidBrush(Theme.Maple)) g.FillRectangle(b, 0, 0, 3, Height);
            }
            y += Write(g, draw, Lang.T(title), Theme.StepTitle, Theme.Text, Pad, y, inner) + 2;
            y += Write(g, draw, Lang.T(intro), Theme.Small, Theme.Soft, Pad, y, inner) + 10;

            int n = levels.Count, w = (inner - Gap * (n - 1)) / n, textBottom = 0;
            for (int i = 0; i < n; i++)
            {
                var l = levels[i];
                int x = Pad + i * (w + Gap);
                bool on = i == active;
                if (draw)
                {
                    g.DrawImage(l.Picture, new Rectangle(x, y, w, PictureHeight));
                    using (var pen = new Pen(on ? Theme.Maple : Theme.Alpha(Theme.ElectricSoft, 90), on ? 3f : 1f))
                        g.DrawRectangle(pen, x, y, w - 1, PictureHeight - 1);
                }
                int ty = y + PictureHeight + 7;
                ty += Write(g, draw, Lang.T(l.Name), Theme.BodyBold, on ? Theme.MapleSoft : Theme.Text, x, ty, w);
                ty += Write(g, draw, Lang.T(l.Text), Theme.Small, Theme.Soft, x, ty, w);
                textBottom = Math.Max(textBottom, ty);
            }
            y = textBottom + 8;
            if (draw) using (var pen = new Pen(Theme.Alpha(Theme.ElectricSoft, 60), 1f)) g.DrawLine(pen, Pad, y, TipWidth - Pad, y);
            y += 7;
            y += Write(g, draw, Lang.T(kind == QualityKind.Bitrate ? "Matériel conseillé" : "Cartes graphiques conseillées (à titre indicatif)"), Theme.CardTitle, Theme.ElectricSoft, Pad, y, inner) + 3;
            int cardsBottom = y;
            for (int i = 0; i < n; i++)
            {
                int cy = y;
                foreach (var card in levels[i].Cards)
                    cy += Write(g, draw, Lang.T(card), Theme.Small, i == active ? Theme.Text : Theme.Soft, Pad + i * (w + Gap), cy, w);
                cardsBottom = Math.Max(cardsBottom, cy);
            }
            y = cardsBottom;
            if (advice != null)
                y += 7 + Write(g, draw, Lang.T("Conseillé pour ta carte") + " (" + Gpu.Short + ") : " + Lang.T(advice), Theme.BodyBold, Theme.Green, Pad, y + 7, inner);
            y += 5;
            y += Write(g, draw, Lang.T("Images de démonstration zoomées : dans le casque, l'écart est plus discret."), Theme.Small, Theme.Dim, Pad, y, inner);
            return y + 12;
        }

        static int Write(Graphics g, bool draw, string text, Font font, Color color, int x, int y, int width)
        {
            var size = g.MeasureString(text, font, width);
            int h = (int)Math.Ceiling(size.Height);
            if (draw) using (var b = new SolidBrush(color)) g.DrawString(text, font, b, new RectangleF(x - 2, y, width + 4, h + 2));
            return h;
        }

        // ---------------------------------------------------------------- Aperçus

        // Morceau du panneau large de 46 pixels d'écran du Quest 3 (2064 px par œil), montré en très grand.
        static readonly Rectangle Zoom = new Rectangle(36, 102, 336, 274);
        const int CropWidth = 46, SceneW = 608, SceneH = 496;
        static readonly Dictionary<string, Bitmap> pictures = new Dictionary<string, Bitmap>();
        static Bitmap scene;

        static Bitmap Cached(string key, Func<Bitmap> make)
        {
            Bitmap b;
            if (!pictures.TryGetValue(key, out b)) pictures[key] = b = make();
            return b;
        }

        static Bitmap Rescale(Image src, int w, int h)
        {
            var b = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(b))
            using (var a = new ImageAttributes())
            {
                a.SetWrapMode(WrapMode.TileFlipXY); // sans liseré sombre sur les bords
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, a);
            }
            return b;
        }

        static Bitmap ResolutionPicture(int eyeWidth)
        {
            return Cached("res" + eyeWidth, () =>
            {
                int w = CropWidth * eyeWidth / 2064;
                using (var small = Rescale(Closeup, w, w * SceneH / SceneW)) return Rescale(small, SceneW, SceneH);
            });
        }

        static Bitmap CompressedPicture(int quality)
        {
            return Cached("jpg" + quality, () =>
            {
                using (var small = Rescale(Closeup, 96, 78))
                using (var ms = new MemoryStream())
                using (var p = new EncoderParameters(1))
                {
                    p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                    small.Save(ms, Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.MimeType == "image/jpeg"), p);
                    ms.Position = 0;
                    using (var back = Image.FromStream(ms)) return Rescale(back, SceneW, SceneH);
                }
            });
        }

        // Vue entière : centre net, bords réduits comme le fait la fovéation d'ALVR.
        static Bitmap FoveationPicture(bool on)
        {
            return Cached("fov" + on, () =>
            {
                const int w = 932, h = 496;
                var wide = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(wide)) DrawScene(g, w, h, 0.62f);
                if (!on) return wide;
                using (var small = Rescale(wide, w / 15, h / 15))
                using (var blurred = Rescale(small, w, h))
                using (var sharp = new TextureBrush(wide))
                using (var g = Graphics.FromImage(blurred))
                {
                    var center = new Rectangle(w / 4, h / 5, w / 2, h * 3 / 5);
                    g.FillRectangle(sharp, center);
                    using (var pen = new Pen(Color.FromArgb(200, 255, 255, 255), 4f) { DashStyle = DashStyle.Dash }) g.DrawRectangle(pen, center);
                    var result = (Bitmap)blurred.Clone();
                    wide.Dispose();
                    return result;
                }
            });
        }

        // Un coup de sabre d'environ 60 ms : une lame par image affichée.
        static Bitmap FpsPicture(int hz)
        {
            return Cached("fps" + hz, () =>
            {
                var b = new Bitmap(SceneW, SceneH, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(b))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Background(g, SceneW, SceneH);
                    var hand = new PointF(SceneW * 0.5f, SceneH * 0.94f);
                    float len = SceneH * 0.8f;
                    double step = 1700.0 / hz; // degrés parcourus entre deux images
                    int count = (int)(100 / step) + 1; // geste d'environ 100 degrés
                    for (int i = 0; i < count; i++)
                    {
                        double a = (-90 + (i - (count - 1) / 2.0) * step) * Math.PI / 180;
                        var tip = new PointF(hand.X + (float)Math.Cos(a) * len, hand.Y + (float)Math.Sin(a) * len);
                        int alpha = i == count - 1 ? 255 : 90 + 90 * i / count;
                        Blade(g, hand, tip, alpha);
                    }
                }
                return b;
            });
        }

        static void Blade(Graphics g, PointF a, PointF b, int alpha)
        {
            for (int w = 34; w >= 14; w -= 5)
                using (var p = new Pen(Color.FromArgb(alpha / 7, 60, 140, 255), w) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, a, b);
            using (var p = new Pen(Color.FromArgb(alpha, 90, 170, 255), 11) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, a, b);
            using (var p = new Pen(Color.FromArgb(alpha, 240, 248, 255), 5) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, a, b);
        }

        static Bitmap Scene
        {
            get
            {
                if (scene != null) return scene;
                scene = new Bitmap(SceneW, SceneH, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(scene)) DrawScene(g, SceneW, SceneH, 1f);
                return scene;
            }
        }

        static Bitmap closeup;
        static Bitmap Closeup
        {
            get { return closeup ?? (closeup = Scene.Clone(Zoom, PixelFormat.Format24bppRgb)); }
        }

        static void Background(Graphics g, int w, int h)
        {
            using (var b = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(14, 20, 58), Color.FromArgb(86, 74, 140), 90f)) g.FillRectangle(b, 0, 0, w, h);
            var rnd = new Random(5);
            for (int i = 0; i < 70; i++)
            {
                float s = 2 + (float)rnd.NextDouble() * 4;
                using (var b = new SolidBrush(Color.FromArgb(120 + rnd.Next(130), 255, 255, 255))) g.FillEllipse(b, rnd.Next(w), rnd.Next(h * 6 / 10), s, s);
            }
        }

        // Décor plein de détails fins : panneau avec du texte, grillage, herbe, lune. « k » : taille des objets.
        static void DrawScene(Graphics g, int w, int h, float k)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            Background(g, w, h);
            float moon = 120 * k;
            using (var b = new SolidBrush(Color.FromArgb(232, 236, 250))) g.FillEllipse(b, w - moon * 1.25f, moon * 0.2f, moon, moon);
            using (var b = new SolidBrush(Color.FromArgb(186, 194, 222)))
            {
                g.FillEllipse(b, w - moon * 1.0f, moon * 0.42f, moon * 0.24f, moon * 0.24f);
                g.FillEllipse(b, w - moon * 0.65f, moon * 0.72f, moon * 0.17f, moon * 0.17f);
            }
            float ground = h * 0.74f;
            // Grillage
            using (var p = new Pen(Color.FromArgb(190, 206, 236), 3.2f * k))
                for (float x = -h; x < w + h; x += 30 * k)
                {
                    g.DrawLine(p, x, ground, x + 210 * k, ground - 210 * k);
                    g.DrawLine(p, x + 210 * k, ground, x, ground - 210 * k);
                }
            using (var b = new LinearGradientBrush(new RectangleF(0, ground - 1, w, h - ground + 2), Color.FromArgb(34, 92, 64), Color.FromArgb(14, 40, 34), 90f)) g.FillRectangle(b, 0, ground, w, h - ground);
            // Herbe
            var rnd = new Random(11);
            for (int i = 0; i < w * 3 / 2; i++)
            {
                float x = rnd.Next(w), y = ground + (float)rnd.NextDouble() * (h - ground) + 6, len = (12 + rnd.Next(26)) * k;
                using (var p = new Pen(Color.FromArgb(40 + rnd.Next(90), 120 + rnd.Next(120), 70 + rnd.Next(70)), 2.6f * k)) g.DrawLine(p, x, y, x + rnd.Next(-9, 10) * k, y - len);
            }
            // Panneau
            float sw = 400 * k, sh = 222 * k, sx = (w - sw) / 2 - (k == 1f ? 40 : 0), sy = ground - 268 * k;
            using (var b = new SolidBrush(Color.FromArgb(70, 76, 104)))
            {
                g.FillRectangle(b, sx + 40 * k, sy + sh, 18 * k, 90 * k);
                g.FillRectangle(b, sx + sw - 58 * k, sy + sh, 18 * k, 90 * k);
            }
            using (var b = new SolidBrush(Color.FromArgb(246, 244, 236))) g.FillRectangle(b, sx, sy, sw, sh);
            using (var b = new SolidBrush(Color.FromArgb(226, 32, 48))) g.FillRectangle(b, sx, sy, sw, 78 * k);
            using (var big = new Font("Impact", 52 * k, GraphicsUnit.Pixel))
            using (var mid = new Font("Arial", 34 * k, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var tiny = new Font("Arial", 25 * k, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var dark = new SolidBrush(Color.FromArgb(24, 28, 52)))
            {
                g.DrawString("LUNA  07", big, Brushes.White, sx + 16 * k, sy + 8 * k);
                g.DrawString("BASE 384 m  >", mid, dark, sx + 14 * k, sy + 92 * k);
                g.DrawString("O2 98%  -  B8 6S5 QOC", tiny, dark, sx + 16 * k, sy + 140 * k);
                g.DrawString("NIV. 3  /  EVA 12:45", tiny, dark, sx + 16 * k, sy + 176 * k);
            }
        }
    }

    // Carte graphique du PC, pour conseiller un réglage. Tier : position dans la liste des résolutions, -1 si inconnue.
    static class Gpu
    {
        public static string Name, Short = "";
        public static int Tier = -1;
        public static bool HasAv1;

        static readonly string[][] Tiers =
        {
            new[] { "GTX 1060", "GTX 1070", "GTX 1080", "GTX 1650", "GTX 1660", "RTX 2060", "RTX 3050", "RX 480", "RX 580", "RX 590", "RX 5500", "RX 5600", "RX 6500" },
            new[] { "GTX 1080 Ti", "RTX 2070", "RTX 2080", "RTX 3060", "RTX 4050", "RTX 4060", "RTX 5050", "RX 5700", "RX 6600", "RX 6650", "RX 7600" },
            new[] { "RTX 2080 Ti", "RTX 3060 Ti", "RTX 3070", "RTX 4060 Ti", "RTX 5060", "RX 6700", "RX 6750", "RX 6800", "RX 7700", "RX 9060" },
            new[] { "RTX 3080", "RTX 3090", "RTX 4070", "RTX 5070", "RX 6800 XT", "RX 6900", "RX 6950", "RX 7800", "RX 7900 GRE", "RX 9070" },
            new[] { "RTX 4070 Ti", "RTX 4080", "RTX 5070 Ti", "RTX 5080", "RX 7900 XT", "RX 9070 XT" },
            new[] { "RTX 4090", "RTX 5090" }
        };

        public static void Detect()
        {
            try
            {
                using (var search = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
                    foreach (ManagementObject o in search.Get())
                        using (o) Consider(o["Name"] as string);
            }
            catch { }
        }

        // Garde la meilleure carte reconnue (un PC portable a aussi une puce graphique intégrée).
        internal static void Consider(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            string best = null;
            int tier = -1;
            for (int t = 0; t < Tiers.Length; t++)
                foreach (var key in Tiers[t])
                    if (name.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0 && (best == null || key.Length > best.Length)) { best = key; tier = t; }
            if (best == null) return;
            if (name.IndexOf("Laptop", StringComparison.OrdinalIgnoreCase) >= 0 || name.TrimEnd().EndsWith("M")) tier = Math.Max(0, tier - 1);
            if (tier <= Tier) return;
            Tier = tier;
            Name = name;
            Short = name.Replace("NVIDIA GeForce ", "").Replace("AMD Radeon ", "").Trim();
            HasAv1 = best.StartsWith("RTX 4") || best.StartsWith("RTX 5") || best.StartsWith("RX 7") || best.StartsWith("RX 9");
        }
    }
}
