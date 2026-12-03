using System;
using System.IO;

namespace OniFramework.Kanim2
{
    // Kept independent of Unity so the live transaction's ownership and disk rollback can run offline.
    internal static class Kanim2Adoption
    {
        internal static string Refusal(bool knownOwner, bool chain, bool active, bool sameOwner,
            bool exported, bool claimant, int classicFolders, bool stock = false)
        {
            if (stock) return "stock kanims cannot be converted live";
            if (!knownOwner || !chain || !active) return "unknown mod or LiveDev provenance";
            if (claimant) return "a KANIM2 claimant already holds this name";
            if (!sameOwner && !exported) return "stock, another mod, or unknown provenance: live conversion refused";
            if (classicFolders != 1) return "duplicate or missing shipped classic folder";
            return null;
        }

        internal static string Run(string classic, string backup, string stage, string target, Func<string> adopt)
        {
            bool moved = false, installed = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                Directory.CreateDirectory(Path.GetDirectoryName(backup));
                Directory.Move(classic, backup); moved = true;
                Directory.Move(stage, target); installed = true;
                string why = adopt();
                if (why != null) throw new InvalidOperationException(why);
                return null;
            }
            catch (Exception ex)
            {
                string rollback = null;
                try { if (installed) Directory.Move(target, stage); }
                catch (Exception err) { rollback = " restore KANIM2: " + err.Message; }
                try { if (moved) Directory.Move(backup, classic); }
                catch (Exception err) { rollback += " restore classic: " + err.Message; }
                return ex.Message + (rollback == null ? "" : "; rollback incomplete:" + rollback);
            }
        }
    }
}
