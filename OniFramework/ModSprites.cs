using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A mod's own images as game sprites, by id.
	///
	/// WHY THIS EXISTS. Everything in ONI that shows a picture by name -- a codex page or image, a
	/// codex category icon, a conversion panel's aid icon, a status item -- looks the name up in
	/// <c>Assets.Sprites</c>, and a mod has no supported way to put anything there. Each mod has so
	/// far carried its own copy of the same few lines (UtilLibs' <c>AddSpriteToAssets</c>, PLib's
	/// <c>PUIUtils.LoadSprite</c>), and none of them survives the startup order below. The
	/// framework offers it, so any mod can supply the art for its own encyclopedia pages, elements,
	/// conversions and systems.
	///
	/// STARTUP ORDER. <c>Assets.OnPrefabInit</c> builds <c>Assets.Sprites</c> as a NEW dictionary from
	/// the game's own sprite assets, and a mod's <c>OnLoad</c> runs before that. A sprite written
	/// straight into the dictionary from <c>OnLoad</c> has nowhere to go, and one written into an
	/// earlier dictionary is dropped when the new one replaces it. So every sprite is kept here and
	/// written into whichever dictionary is current: at once when it exists, and again by a
	/// postfix on <c>Assets.OnPrefabInit</c> whenever the game builds one.
	///
	/// The postfix is installed by the first <see cref="Add"/>, not by loading the framework:
	/// a game where no mod adds a sprite patches nothing.
	///
	/// Element icons are not sprites in ONI (they come from the element's kanim) and are not
	/// handled here.
	/// </summary>
	public static class ModSprites
	{
		private sealed class Entry
		{
			internal Sprite Sprite;
			internal bool ReplaceExisting;
		}

		private static readonly Dictionary<string, Entry> sprites = new Dictionary<string, Entry>();
		private static bool installed;

		/// <summary>
		/// Loads <c>&lt;modPath&gt;/assets/&lt;file&gt;</c> (a PNG; ".png" is added when
		/// <paramref name="file"/> has no extension) and makes it the sprite
		/// <paramref name="spriteId"/>. <paramref name="modPath"/> is the mod's folder, which a
		/// <c>UserMod2</c> has as <c>path</c>.
		///
		/// Call from <c>OnLoad</c> or any time after. A sprite id the game already has is refused
		/// unless <paramref name="replaceExisting"/> is true, so a mod cannot repaint a vanilla
		/// icon by accident. Returns the sprite, or null when the file is missing, unreadable or
		/// the id is refused (each logged with the reason).
		/// </summary>
		public static Sprite Add(string spriteId, string modPath, string file, bool replaceExisting = false)
		{
			if (string.IsNullOrEmpty(file))
			{
				FrameworkLog.Error("ModSprites: '" + spriteId + "' names no file");
				return null;
			}
			string path = Path.Combine(Path.Combine(modPath ?? string.Empty, "assets"),
				Path.HasExtension(file) ? file : file + ".png");
			byte[] bytes;
			try
			{
				bytes = File.ReadAllBytes(path);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("ModSprites: cannot read " + path + " for '" + spriteId + "': " + e.Message);
				return null;
			}
			return AddBytes(spriteId, bytes, path, replaceExisting);
		}

		/// <summary>
		/// The same as <see cref="Add"/> for a PNG embedded in <paramref name="assembly"/> as
		/// <paramref name="resourceName"/> (the full manifest name), for a mod that ships one DLL.
		/// </summary>
		public static Sprite AddEmbedded(string spriteId, Assembly assembly, string resourceName,
			bool replaceExisting = false)
		{
			if (assembly == null || string.IsNullOrEmpty(resourceName))
			{
				FrameworkLog.Error("ModSprites: '" + spriteId + "' needs an assembly and a resource name");
				return null;
			}
			byte[] bytes;
			using (Stream stream = assembly.GetManifestResourceStream(resourceName))
			{
				if (stream == null)
				{
					FrameworkLog.Error("ModSprites: " + assembly.GetName().Name + " has no resource '"
						+ resourceName + "' for '" + spriteId + "'");
					return null;
				}
				bytes = new byte[stream.Length];
				int read = 0;
				while (read < bytes.Length)
				{
					int n = stream.Read(bytes, read, bytes.Length - read);
					if (n <= 0)
					{
						break;
					}
					read += n;
				}
			}
			return AddBytes(spriteId, bytes, assembly.GetName().Name + ":" + resourceName, replaceExisting);
		}

		/// <summary>
		/// The sprite <paramref name="spriteId"/>, a mod's or the game's, or null when neither has
		/// it. Never logs, so it is safe to call to ask whether a sprite exists.
		/// </summary>
		public static Sprite Get(string spriteId)
		{
			if (string.IsNullOrEmpty(spriteId))
			{
				return null;
			}
			Entry entry;
			if (sprites.TryGetValue(spriteId, out entry))
			{
				return entry.Sprite;
			}
			return Assets.GetSprite(spriteId);
		}

		private static Sprite AddBytes(string spriteId, byte[] bytes, string source, bool replaceExisting)
		{
			if (string.IsNullOrEmpty(spriteId))
			{
				FrameworkLog.Error("ModSprites: a sprite from " + source + " has no id");
				return null;
			}
			if (sprites.ContainsKey(spriteId) && !replaceExisting)
			{
				FrameworkLog.Error("ModSprites: '" + spriteId + "' from " + source
					+ " is already a mod sprite; pass replaceExisting to replace it");
				return null;
			}

			Texture2D texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
			if (!LoadImage(texture, bytes))
			{
				UnityEngine.Object.Destroy(texture);
				FrameworkLog.Error("ModSprites: " + source + " is not a readable PNG ('" + spriteId + "')");
				return null;
			}
			texture.name = spriteId;
			texture.filterMode = FilterMode.Bilinear;
			texture.wrapMode = TextureWrapMode.Clamp;

			Sprite sprite = Sprite.Create(texture, new Rect(0f, 0f, texture.width, texture.height),
				new Vector2(0.5f, 0.5f), 100f);
			// Vanilla keys Assets.Sprites by the sprite's name, so the name is the id.
			sprite.name = spriteId;

			Entry entry = new Entry { Sprite = sprite, ReplaceExisting = replaceExisting };
			sprites[spriteId] = entry;
			Install();
			if (Assets.Sprites != null && !Publish(spriteId, entry, Assets.Sprites))
			{
				sprites.Remove(spriteId);
				return null;
			}
			return sprite;
		}

		private static Func<Texture2D, byte[], bool> loadImage;

		// UnityEngine.ImageConversion.LoadImage, bound by reflection: the vendored
		// UnityEngine.ImageConversionModule is built against netstandard 2.1 and this assembly
		// against 2.0 (CS1705 when referenced), while the game itself always has it loaded.
		// Also Kanim2Loader's page loader.
		internal static bool LoadImage(Texture2D texture, byte[] bytes)
		{
			if (loadImage == null)
			{
				Type conversion = Type.GetType("UnityEngine.ImageConversion, UnityEngine.ImageConversionModule");
				MethodInfo method = conversion == null ? null : conversion.GetMethod("LoadImage",
					BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Texture2D), typeof(byte[]) }, null);
				if (method == null)
				{
					FrameworkLog.Error("ModSprites: UnityEngine.ImageConversion.LoadImage(Texture2D, byte[]) not found");
					return false;
				}
				loadImage = (Func<Texture2D, byte[], bool>)Delegate.CreateDelegate(
					typeof(Func<Texture2D, byte[], bool>), method);
			}
			return loadImage(texture, bytes);
		}

		// Writes one sprite into the game's dictionary. False when the game already has the id
		// and the caller did not ask to replace it.
		private static bool Publish(string spriteId, Entry entry, Dictionary<HashedString, Sprite> into)
		{
			HashedString key = new HashedString(spriteId);
			Sprite existing;
			if (into.TryGetValue(key, out existing) && existing != entry.Sprite && !entry.ReplaceExisting
				&& !IsOurs(existing))
			{
				FrameworkLog.Error("ModSprites: '" + spriteId
					+ "' is a game sprite; pass replaceExisting to replace it");
				return false;
			}
			into[key] = entry.Sprite;
			return true;
		}

		private static bool IsOurs(Sprite sprite)
		{
			foreach (Entry entry in sprites.Values)
			{
				if (entry.Sprite == sprite)
				{
					return true;
				}
			}
			return false;
		}

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			// Declared in the patch table.
			if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(ModSprites).Assembly), typeof(Assets), "OnPrefabInit", null,
				PatchKind.Postfix, typeof(ModSprites), nameof(AssetsOnPrefabInitPostfix)))
			{
				FrameworkLog.Error("ModSprites: Assets.OnPrefabInit not found; mod sprites added before "
					+ "the game's assets load will not appear");
			}
		}

		// Not attributed, for the reason in the class summary.
		private static void AssetsOnPrefabInitPostfix()
		{
			if (Assets.Sprites == null)
			{
				return;
			}
			List<string> refused = null;
			foreach (KeyValuePair<string, Entry> pair in sprites)
			{
				if (!Publish(pair.Key, pair.Value, Assets.Sprites))
				{
					(refused ?? (refused = new List<string>())).Add(pair.Key);
				}
			}
			if (refused != null)
			{
				foreach (string id in refused)
				{
					sprites.Remove(id);
				}
			}
			FrameworkLog.Info("ModSprites: " + sprites.Count + " mod sprite(s) in Assets.Sprites");
		}
	}
}
