using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// A MOD CAN SHIP A SHADER: load one out of a Unity AssetBundle that sits beside a mod's DLL.
	///
	/// LIFTED FROM MOD 1, where it was
	/// deliberately internal "until a second caller appears"; the fire visual is that caller. Mod 1's
	/// liquid shader swap and probe now call this one.
	///
	/// ONE LOADER, NOT ONE PER MOD, FOR A HARD REASON: <c>AssetBundle.LoadFromFile</c> THROWS if the
	/// same bundle is loaded twice in a process. Two mods each loading the framework's bundle with
	/// their own copy of this code would each work alone and fail together. Every bundle loaded here
	/// is cached by its full path AND its file name, so a second request for either gets the first
	/// load.
	///
	/// THE FRAMEWORK'S OWN BUNDLE is <see cref="FrameworkBundle"/>, built by
	/// <c>oni/tools/shader-build/build.sh</c> and installed beside OniFramework.dll. It holds
	/// <c>OniFramework/Flame</c> and <c>OniFramework/Spark</c> (the fire visual), Mod 1's
	/// <c>OniFramework/Liquid</c> and the toolchain probe <c>OniFramework/Probe</c>.
	/// </summary>
	public static class ShaderBundles
	{
		/// <summary>The bundle file name of the framework's own shaders.</summary>
		public const string FrameworkBundle = "oniframework-shaders";

		/// <summary>The bundle file name of the framework's compute shaders (kanim2 GPU pack),
		/// beside OniFramework.dll. Separate from <see cref="FrameworkBundle"/> so adding a kernel never moves the
		/// graphics bundle's md5.</summary>
		public const string ComputeBundle = "oniframework-compute";

		private static readonly Dictionary<string, AssetBundle> byPath =
			new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
		private static readonly Dictionary<string, AssetBundle> byName =
			new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// A shader from the framework's own bundle (<see cref="FrameworkBundle"/>, beside
		/// OniFramework.dll), or null. Every failure is written to <paramref name="log"/> (or the
		/// framework log when null) naming the step that failed.
		/// </summary>
		public static Shader LoadFramework(string shaderName, Action<string> log = null)
		{
			return Load(FrameworkDirectory(), FrameworkBundle, shaderName, log);
		}

		/// <summary>
		/// A shader called <paramref name="shaderName"/> (its ShaderLab name, e.g.
		/// <c>"OniFramework/Flame"</c>) out of the bundle file <paramref name="bundleName"/> in
		/// <paramref name="directory"/> -- usually the calling mod's own folder,
		/// <c>Path.GetDirectoryName(typeof(MyMod).Assembly.Location)</c>. Null on any failure, and
		/// also when the player cannot compile the shader for its graphics backend
		/// (<c>Shader.isSupported</c> false).
		/// </summary>
		public static Shader Load(string directory, string bundleName, string shaderName,
			Action<string> log = null)
		{
			if (log == null)
			{
				log = FrameworkLog.Info;
			}
			AssetBundle bundle = LoadBundle(directory, bundleName, log);
			if (bundle == null)
			{
				return null;
			}

			Shader shader = bundle.LoadAsset<Shader>(shaderName);
			if (shader == null)
			{
				// UNITY KEYS BUNDLE ASSETS BY PATH, NOT BY SHADER NAME. `LoadAsset<Shader>(
				// "OniFramework/Probe")` returns null and the asset is at
				// `assets/shaders/oniframeworkprobe.shader` (measured with Mod 1's probe).
				string[] assets = bundle.GetAllAssetNames();
				for (int i = 0; i < assets.Length; i++)
				{
					Shader candidate = bundle.LoadAsset<Shader>(assets[i]);
					if (candidate != null && candidate.name == shaderName)
					{
						shader = candidate;
						break;
					}
				}
			}
			if (shader == null)
			{
				log($"ShaderBundles: '{bundleName}' loaded but holds no shader called '{shaderName}'"
					+ " -- it holds: " + string.Join(", ", bundle.GetAllAssetNames()));
				return null;
			}
			if (!shader.isSupported)
			{
				log($"ShaderBundles: '{shaderName}' loaded but isSupported is FALSE: the player "
					+ "could not compile it for this graphics backend");
				return null;
			}
			return shader;
		}

		/// <summary>
		/// A compute shader from the framework's compute bundle (<see cref="ComputeBundle"/>, beside OniFramework.dll),
		/// or null. <paramref name="name"/> is the asset's name, which for a compute shader is its file name without
		/// <c>.compute</c> (a compute shader has no ShaderLab name).
		/// </summary>
		public static ComputeShader LoadComputeFramework(string name, Action<string> log = null)
		{
			return LoadCompute(FrameworkDirectory(), ComputeBundle, name, log);
		}

		/// <summary>
		/// A compute shader called <paramref name="name"/> out of the bundle file <paramref name="bundleName"/> in
		/// <paramref name="directory"/>, through the same one-load-per-process cache as <see cref="Load"/>. Null on any
		/// failure, and also when the player's device has no compute support (<c>SystemInfo.supportsComputeShaders</c>
		/// false), each written to <paramref name="log"/> naming the step.
		/// </summary>
		public static ComputeShader LoadCompute(string directory, string bundleName, string name,
			Action<string> log = null)
		{
			if (log == null)
			{
				log = FrameworkLog.Info;
			}
			if (!SystemInfo.supportsComputeShaders)
			{
				log($"ShaderBundles: SystemInfo.supportsComputeShaders is FALSE on {SystemInfo.graphicsDeviceType}; "
					+ $"no compute shader '{name}'");
				return null;
			}
			AssetBundle bundle = LoadBundle(directory, bundleName, log);
			if (bundle == null)
			{
				return null;
			}
			// Bundle assets are keyed by path (see Load); match the asset's own name over every entry.
			string[] assets = bundle.GetAllAssetNames();
			for (int i = 0; i < assets.Length; i++)
			{
				ComputeShader candidate = bundle.LoadAsset<ComputeShader>(assets[i]);
				if (candidate != null && candidate.name == name)
				{
					return candidate;
				}
			}
			log($"ShaderBundles: '{bundleName}' loaded but holds no compute shader called '{name}' -- it holds: "
				+ string.Join(", ", assets));
			return null;
		}

		/// <summary>The folder OniFramework.dll was loaded from, or null when it is not loaded.
		/// Found by assembly name: this code lives in OniFramework.Library (since 1.1), whose own
		/// folder is not the framework's.</summary>
		public static string FrameworkDirectory()
		{
			foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
			{
				try
				{
					if (asm.GetName().Name == "OniFramework" && !string.IsNullOrEmpty(asm.Location))
					{
						return Path.GetDirectoryName(asm.Location);
					}
				}
				catch (Exception)
				{
					// A dynamic or unreadable assembly is not the framework; keep looking.
				}
			}
			return null;
		}

		private static AssetBundle LoadBundle(string directory, string bundleName, Action<string> log)
		{
			AssetBundle cached;
			if (byName.TryGetValue(bundleName, out cached) && cached != null)
			{
				return cached;
			}
			if (string.IsNullOrEmpty(directory))
			{
				log($"ShaderBundles: no directory to look for '{bundleName}' in");
				return null;
			}
			string path = Path.Combine(directory, bundleName);
			if (byPath.TryGetValue(path, out cached) && cached != null)
			{
				return cached;
			}
			if (!File.Exists(path))
			{
				log($"ShaderBundles: NO BUNDLE at {path}. oni/tools/shader-build/build.sh writes it; "
					+ "if it ran, the deploy is what dropped it");
				return null;
			}

			AssetBundle bundle;
			try
			{
				bundle = AssetBundle.LoadFromFile(path);
			}
			catch (Exception e)
			{
				log($"ShaderBundles: AssetBundle.LoadFromFile THREW for {path}: "
					+ $"{e.GetType().Name}: {e.Message}");
				return null;
			}
			if (bundle == null)
			{
				log($"ShaderBundles: AssetBundle.LoadFromFile returned null for {path}, which is how "
					+ "Unity reports a bundle built by an incompatible editor, a corrupt file, or a "
					+ "bundle of the same name already loaded by code that did not come through here");
				return null;
			}
			log($"ShaderBundles: loaded {path} ({new FileInfo(path).Length} bytes): "
				+ string.Join(", ", bundle.GetAllAssetNames()));
			byPath[path] = bundle;
			byName[bundleName] = bundle;
			return bundle;
		}
	}
}
