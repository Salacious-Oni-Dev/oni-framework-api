using System;
using System.Collections.Generic;

namespace OniFramework.Kanim2
{
    /// <summary>
    /// The stand-in a loader registers
    /// under the name of a kanim2 file it had to skip, so a def that names it never holds a null anim.
    /// <para>Why it is needed: <c>Assets.GetAnim</c> only warns and returns null for a missing name;
    /// <c>BuildingTemplates.CreateBuildingDef</c> stores that null in <c>AnimFiles</c>;
    /// <c>BuildingLoader</c> hands it to the controller, and the controller reads
    /// <c>animFiles[0].IsBuildLoaded</c>: a null reference while the prefabs are made.</para>
    /// <para>The stand-in: one symbol <see cref="Symbol"/>, one magenta frame one cell (100 x 100 px) square, its
    /// bottom on the origin, on one <see cref="PageSize"/> x <see cref="PageSize"/> page; one single-frame anim per
    /// anim name the skipped file declared (when parsing got that far) plus <c>ui</c>, so the build menu icon is
    /// magenta too (Klei's <c>Def</c> reads anim "ui").</para>
    /// </summary>
    public static class Kanim2Placeholder
    {
        /// <summary>The stand-in's one symbol: "ui", because the build menu icon is the symbol named after the anim
        /// "ui" when no symbol name is given; any other name shows the "unknown"
        /// sprite.</summary>
        public const string Symbol = "ui";

        /// <summary>The page's width and height in pixels.</summary>
        public const int PageSize = 4;

        /// <summary>The page's file name in the document (atlas: keep). The page is made in memory, never read.</summary>
        public const string PageName = "kanim2_placeholder.png";

        /// <summary>The frame's drawn width and height in kanim2 px (one cell).</summary>
        public const float CellPx = 100f;

        /// <summary>The page colour, RGBA: opaque magenta.</summary>
        public static readonly byte[] Colour = { 255, 0, 255, 255 };

        /// <summary>The atlas: keep document of the stand-in for <paramref name="name"/> (the file's name without
        /// <c>_kanim</c>). Each name in <paramref name="anims"/> that is not null or empty becomes one anim, once,
        /// in the order given; <c>ui</c> is added when absent. It validates and compiles with a page size of
        /// <see cref="PageSize"/>.</summary>
        public static Kanim2File Make(string name, IEnumerable<string> anims)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("a placeholder needs the file's name", nameof(name));
            }
            var f = new Kanim2File { Name = name, Atlas = "keep" };
            f.Pages.Add(PageName);
            var sym = new Kanim2Symbol { Name = Symbol };
            sym.Frames.Add(new Kanim2SymbolFrame
            {
                Rect = new[] { 0, 0, PageSize, PageSize },
                Size = new[] { CellPx, CellPx },
                Center = new[] { 0f, CellPx / 2f },
            });
            f.Symbols.Add(sym);
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (anims != null)
            {
                foreach (string a in anims)
                {
                    if (!string.IsNullOrEmpty(a) && seen.Add(a))
                    {
                        names.Add(a);
                    }
                }
            }
            if (seen.Add("ui"))
            {
                names.Add("ui");
            }
            foreach (string a in names)
            {
                var frame = new Kanim2Frame();
                frame.Elements.Add(new Kanim2Element { Symbol = Symbol, Transform = new[] { 1f, 0f, 0f, 1f, 0f, 0f } });
                var anim = new Kanim2Anim { Name = a, Rate = Kanim2File.DefaultRate };
                anim.Frames.Add(frame);
                f.Anims.Add(anim);
            }
            return f;
        }

        /// <summary>The page pixels: <see cref="PageSize"/> squared RGBA pixels of <see cref="Colour"/>, row by row.</summary>
        public static byte[] PagePixels()
        {
            var px = new byte[PageSize * PageSize * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                Buffer.BlockCopy(Colour, 0, px, i, 4);
            }
            return px;
        }
    }
}
