using System.Collections.Generic;
using UnityEngine;

namespace OniFramework.Kanim2
{
	/// <summary>
	/// Effects attached to parts: the lux / light_colour / light_range, fx, sound and digits bindings of <see cref="Kanim2Bound"/>.
	///
	/// <para><b>Light.</b> One child GameObject per (instance, anchor symbol = the binding's first symbol) holding a Light2D,
	/// so a building's own Light2D is untouched; autoRespondToOperational false. Created at the first non-zero lux;
	/// lux 0 = enabled false (OnCmpDisable runs FullRemove). Lux and Color only set the pending
	/// emitter state and Range only marks it dirty; the grid is rewritten only by FullRefresh
	/// (Light2D), OnCmpEnable or OnSpawn, so every moved output calls FullRefresh once, and an anchor
	/// that moves inside its cell writes Offset only (render side, LightBuffer). The anchor is Klei's LightSymbolTracker
	/// formula, (GetTransformMatrix() * GetSymbolLocalTransform(sym)).MultiplyPoint(o), with o the symbol's offset
	/// binding (dx, dy, 0) or 0; it is evaluated when a param moves and, for track: true, when the frame index
	/// changes (an int compare per tracked light per frame, no ramp evaluation).</para>
	///
	/// <para><b>FX.</b> FXHelpers.CreateEffect(fx, anchor, parent) playing fx_anim Loop while fx_when holds, destroyed when
	/// it drops; once: spawned on the rising edge, played Once, destroyed on its anim complete.</para>
	///
	/// <para><b>Sound.</b> LoopingSounds.SetParameter on the entity when the value moves by 1e-3 and
	/// the event is playing; the fw never starts a sound.</para>
	///
	/// <para><b>Digits.</b> The binding's symbols are slots, filled right to left from the formatted value (as
	/// Stationeers LogicDisplay.SetDisplay); a slot shows the glyph symbol by a SymbolOverrideController override and
	/// is hidden when the text is shorter; a text longer than the slots drops its leftmost characters. Only moved
	/// slots are written.</para>
	///
	/// <para>Lights, FX and sounds wait until the controller is spawned (LoadAnims also runs on prefab templates and fade
	/// children); a fade child never gets them.</para>
	/// </summary>
	internal sealed partial class Kanim2Bound
	{
		private sealed class G3Light
		{
			public string Anchor;
			public HashedString Hash;
			public int OffsetBind = -1;
			public bool Track;
			public GameObject Go;
			public Light2D Light;
			public int Lux;
			public Color Colour = Color.white;
			public float Range = 4f;
			public int Cell = Grid.InvalidCell;
			public int Frame = int.MinValue;
		}

		private Dictionary<string, G3Light> lights;
		private KBatchedAnimController[] fxLive;
		private char[][] digitLast;
		private string[] soundPath;
		private bool g3Pending;
		private bool fadeChild;
		// Unity Start ran: the entity is live (LoadAnims also runs on inactive prefab templates, which never start).
		private bool started;

		private void Start()
		{
			started = true;
		}

		// LoopingSounds.SetParameter(string, HashedString, float), bound once: calling it directly
		// would need the FMODUnity reference only for its EventReference overload.
		private static System.Action<LoopingSounds, string, HashedString, float> setParameter;

		private static System.Action<LoopingSounds, string, HashedString, float> SetParameter
		{
			get
			{
				if (setParameter == null)
				{
					System.Reflection.MethodInfo m = HarmonyLib.AccessTools.Method(typeof(LoopingSounds), "SetParameter",
						new[] { typeof(string), typeof(HashedString), typeof(float) });
					setParameter = (System.Action<LoopingSounds, string, HashedString, float>)System.Delegate.CreateDelegate(
						typeof(System.Action<LoopingSounds, string, HashedString, float>), m);
				}
				return setParameter;
			}
		}

		internal static bool IsG3Object(string property)
		{
			return Kanim2Bindings.IsLightProperty(property) || property == "fx" || property == "sound";
		}

		/// <summary>Allocates the G3 state for the current file (Attach), after any old state was dropped.</summary>
		private void SetupG3()
		{
			Kanim2File doc = Files.Doc;
			int n = doc.Binds.Count;
			fxLive = new KBatchedAnimController[n];
			digitLast = new char[n][];
			soundPath = new string[n];
			lights = null;
			for (int i = 0; i < n; i++)
			{
				Kanim2Bind bd = doc.Binds[i];
				if (bd.Property == "digits")
				{
					digitLast[i] = new char[bd.Symbols.Count];
				}
				if (Kanim2Bindings.IsLightProperty(bd.Property) && bd.Symbols.Count > 0)
				{
					lights = lights ?? new Dictionary<string, G3Light>();
					if (!lights.TryGetValue(bd.Symbols[0], out G3Light L))
					{
						L = new G3Light { Anchor = bd.Symbols[0], Hash = new HashedString(bd.Symbols[0]), OffsetBind = OffsetBindOf(bd.Symbols[0]) };
						lights[bd.Symbols[0]] = L;
					}
					if (bd.Property == "lux" && (bd.Track ?? false))
					{
						L.Track = true;
					}
				}
			}
			if (lights != null)
			{
				foreach (G3Light L in lights.Values)
				{
					if (L.Track)
					{
						Kanim2Params.tracked.Add(this);
						break;
					}
				}
			}
		}

		private int OffsetBindOf(string symbol)
		{
			List<Kanim2Bind> binds = Files.Doc.Binds;
			for (int i = 0; i < binds.Count; i++)
			{
				if (binds[i].Property == "offset" && binds[i].Symbols.Contains(symbol))
				{
					return i;
				}
			}
			return -1;
		}

		/// <summary>Destroys this controller's lights and FX (re-attach, detach, fade child).</summary>
		private void DropG3()
		{
			if (lights != null)
			{
				foreach (G3Light L in lights.Values)
				{
					if (L.Go != null)
					{
						Object.Destroy(L.Go);
					}
				}
			}
			lights = null;
			if (fxLive != null)
			{
				for (int i = 0; i < fxLive.Length; i++)
				{
					if (fxLive[i] != null)
					{
						Util.KDestroyGameObject(fxLive[i].gameObject);
					}
					fxLive[i] = null;
				}
			}
			Kanim2Params.tracked.Remove(this);
			Kanim2Params.pendingG3.Remove(this);
			g3Pending = false;
		}

		/// <summary>True when lights / FX / sounds may act now; otherwise queues one flush for when the controller spawns.</summary>
		private bool G3Ready()
		{
			if (fadeChild)
			{
				return false;
			}
			if (started)
			{
				return true;
			}
			if (!g3Pending)
			{
				g3Pending = true;
				Kanim2Params.pendingG3.Add(this);
				Kanim2Params.EnsureHost();
			}
			return false;
		}

		/// <summary>Host: the controller spawned; applies every light / fx / sound binding once. False while still waiting.</summary>
		internal bool FlushG3()
		{
			if (Files == null || kbac == null || fadeChild)
			{
				g3Pending = false;
				return true;
			}
			if (!started)
			{
				return false;
			}
			g3Pending = false;
			for (int i = 0; i < Files.Doc.Binds.Count; i++)
			{
				if (IsG3Object(Files.Doc.Binds[i].Property))
				{
					// What was evaluated while waiting never reached the light / effect / sound: write it now.
					for (int k = 0; k < last[i].Length; k++)
					{
						last[i][k] = float.NaN;
					}
					Apply(i);
				}
			}
			FlushLights();
			return true;
		}

		/// <summary>Host, every frame, tracked lights only: re-anchors when the frame index changed.</summary>
		internal void TrackTick()
		{
			if (lights == null || kbac == null)
			{
				return;
			}
			foreach (G3Light L in lights.Values)
			{
				if (L.Track && L.Light != null && L.Light.enabled && kbac.currentFrame != L.Frame)
				{
					L.Frame = kbac.currentFrame;
					FlushLight(L);
				}
			}
		}

		/// <summary>After a param moved (and after attach / the spawn flush): one flush per light, so the lux, colour and
		/// range bindings of one Set cost at most one grid rewrite; also re-anchors (an offset binding may have moved).</summary>
		private void FlushLights()
		{
			if (lights == null || !G3Ready())
			{
				return;
			}
			foreach (G3Light L in lights.Values)
			{
				FlushLight(L);
			}
		}

		private Vector2 AnchorOffset(HashedString symbol, int offsetBind)
		{
			Vector3 o = Vector3.zero;
			if (offsetBind >= 0 && last[offsetBind] != null && !float.IsNaN(last[offsetBind][0]))
			{
				o = new Vector3(last[offsetBind][0], last[offsetBind][1], 0f);
			}
			Matrix2x3 local = kbac.GetSymbolLocalTransform(symbol, out bool _);
			Vector3 p = (kbac.GetTransformMatrix() * local).MultiplyPoint(o);
			Vector3 at = kbac.transform.GetPosition();
			return new Vector2(p.x - at.x, p.y - at.y);
		}

		// ------------------------------------------------------------------ light

		private void ApplyLight(int i, Kanim2Bind bd, float v)
		{
			if (bd.Symbols.Count == 0 || lights == null || !lights.TryGetValue(bd.Symbols[0], out G3Light L) || bd.Ramp == null || bd.Ramp.Count == 0)
			{
				return;
			}
			float[] l = last[i];
			switch (bd.Property)
			{
				case "lux":
				{
					int lux = Mathf.Max(0, Mathf.RoundToInt(Kanim2Bindings.Eval1(bd.Ramp, bd.Step, v)));
					if (!float.IsNaN(l[0]) && (int)l[0] == lux)
					{
						return;
					}
					l[0] = lux;
					L.Lux = lux;
					break;
				}
				case "light_colour":
				{
					Kanim2Bindings.Eval(bd.Ramp, bd.Step, v, scratch);
					var c = new Color(Byte(scratch[0]) / 255f, Byte(scratch[1]) / 255f, Byte(scratch[2]) / 255f, Byte(scratch[3]) / 255f);
					if (L.Colour == c && !float.IsNaN(l[0]))
					{
						return;
					}
					for (int k = 0; k < 4; k++)
					{
						l[k] = scratch[k];
					}
					L.Colour = c;
					break;
				}
				case "light_range":
				{
					float r = Mathf.Max(0f, Kanim2Bindings.Eval1(bd.Ramp, bd.Step, v));
					if (Near(l[0], r, 1e-3f))
					{
						return;
					}
					l[0] = r;
					L.Range = r;
					break;
				}
			}
			// The light itself is written once per Set by FlushLights.
		}

		/// <summary>Writes the light's outputs that differ from what it holds; one grid rewrite at most.</summary>
		private void FlushLight(G3Light L)
		{
			bool on = L.Lux > 0;
			if (L.Light == null)
			{
				if (!on)
				{
					return;
				}
				L.Go = new GameObject(kbac.name + ".kanim2light." + L.Anchor);
				L.Go.SetActive(false);
				L.Go.transform.SetParent(kbac.transform, false);
				L.Light = L.Go.AddComponent<Light2D>();
				L.Light.autoRespondToOperational = false;
				L.Light.shape = LightShape.Circle;
				L.Light.drawOverlay = true;
				L.Light.Lux = L.Lux;
				L.Light.Color = L.Colour;
				L.Light.overlayColour = L.Colour;
				L.Light.Range = L.Range;
				L.Light.Offset = AnchorOffset(L.Hash, L.OffsetBind);
				L.Cell = Grid.PosToCell(kbac.transform.GetPosition() + (Vector3)L.Light.Offset);
				L.Go.SetActive(true);
				// Light2D.OnSpawn (Start) writes the grid once with the pending state.
				Kanim2Params.LightWrites++;
				Kanim2Params.LightRefreshes++;
				return;
			}
			Light2D light = L.Light;
			bool refresh = false;
			if (light.Lux != L.Lux)
			{
				light.Lux = L.Lux;
				Kanim2Params.LightWrites++;
				refresh = true;
			}
			if (light.Color != L.Colour)
			{
				light.Color = L.Colour;
				light.overlayColour = L.Colour;
				Kanim2Params.LightWrites++;
				refresh = true;
			}
			if (Mathf.Abs(light.Range - L.Range) > 1e-3f)
			{
				light.Range = L.Range;
				Kanim2Params.LightWrites++;
				refresh = true;
			}
			Vector2 off = AnchorOffset(L.Hash, L.OffsetBind);
			if (off != light.Offset)
			{
				light.Offset = off;
				Kanim2Params.LightWrites++;
				int cell = Grid.PosToCell(kbac.transform.GetPosition() + (Vector3)off);
				if (cell != L.Cell)
				{
					L.Cell = cell;
					refresh = true;
				}
			}
			if (!on)
			{
				if (light.enabled)
				{
					light.enabled = false;
					Kanim2Params.LightWrites++;
					Kanim2Params.LightRefreshes++;
				}
				return;
			}
			if (!light.enabled)
			{
				// OnCmpEnable writes the grid.
				light.enabled = true;
				Kanim2Params.LightWrites++;
				Kanim2Params.LightRefreshes++;
				return;
			}
			if (refresh && light.isSpawned)
			{
				// Before its OnSpawn the light has written nothing; OnSpawn writes the pending state.
				light.FullRefresh();
				Kanim2Params.LightRefreshes++;
			}
		}

		// ------------------------------------------------------------------ fx

		private void ApplyFx(int i, Kanim2Bind bd, Kanim2Param prm, float v)
		{
			if (!G3Ready())
			{
				return;
			}
			bool cond = Kanim2Bindings.Visible(bd, prm, v);
			bool was = last[i][0] == 1f;
			last[i][0] = cond ? 1f : 0f;
			if (bd.Once ?? false)
			{
				if (cond && !was)
				{
					SpawnFx(i, bd, true);
				}
				return;
			}
			if (cond && fxLive[i] == null)
			{
				fxLive[i] = SpawnFx(i, bd, false);
			}
			else if (!cond && fxLive[i] != null)
			{
				Util.KDestroyGameObject(fxLive[i].gameObject);
				fxLive[i] = null;
			}
		}

		private KBatchedAnimController SpawnFx(int i, Kanim2Bind bd, bool once)
		{
			HashedString anchor = bd.Symbols.Count > 0 ? new HashedString(bd.Symbols[0]) : HashedString.Invalid;
			Vector3 pos = kbac.transform.GetPosition();
			if (bd.Symbols.Count > 0)
			{
				pos += (Vector3)AnchorOffset(anchor, OffsetBindOf(bd.Symbols[0]));
			}
			pos.z = Grid.GetLayerZ(Grid.SceneLayer.FXFront);
			KBatchedAnimController fx = FXHelpers.CreateEffect(bd.Fx, pos, kbac.transform, false, Grid.SceneLayer.FXFront);
			if (fx == null)
			{
				return null;
			}
			fx.gameObject.AddComponent<Kanim2FxLife>();
			if (once)
			{
				fx.onAnimComplete += _ => Util.KDestroyGameObject(fx.gameObject);
				fx.Play(bd.FxAnim, KAnim.PlayMode.Once);
			}
			else
			{
				fx.Play(bd.FxAnim, KAnim.PlayMode.Loop);
			}
			Kanim2Params.FxSpawns++;
			return fx;
		}

		// ------------------------------------------------------------------ sound

		private void ApplySound(int i, Kanim2Bind bd, float v)
		{
			if (!G3Ready())
			{
				return;
			}
			float sv = bd.Ramp != null && bd.Ramp.Count > 0 ? Kanim2Bindings.Eval1(bd.Ramp, bd.Step, v) : v;
			if (Near(last[i][0], sv, 1e-3f))
			{
				return;
			}
			LoopingSounds ls = kbac.GetComponent<LoopingSounds>();
			string path = soundPath[i] ?? (soundPath[i] = GlobalAssets.GetSound(bd.Sound, true) ?? bd.Sound);
			if (ls == null || !ls.IsSoundPlaying(path))
			{
				return;
			}
			SetParameter(ls, path, new HashedString(bd.SoundParam), sv);
			last[i][0] = sv;
			Kanim2Params.SoundWrites++;
		}

		// ------------------------------------------------------------------ digits

		/// <summary>True when a slot's visibility was written (the caller marks the batch dirty).</summary>
		private bool ApplyDigits(int i, Kanim2Bind bd, float v)
		{
			char[] lc = digitLast[i];
			string text = Kanim2Bindings.DigitText(bd, v);
			int n = bd.Symbols.Count;
			SymbolInstanceGpuData gpu = kbac.symbolInstanceGpuData;
			HashSet<KAnimHashedString> hidden = Kanim2Params.hiddenSet(kbac);
			SymbolOverrideController soc = null;
			bool dirty = false;
			for (int k = 0; k < n; k++)
			{
				int ci = text == null ? -1 : text.Length - n + k;
				char c = ci >= 0 ? text[ci] : ' ';
				if (lc[k] == c)
				{
					continue;
				}
				int slot = symIdx[i][k];
				if (c == ' ' || lc[k] == ' ' || lc[k] == '\0')
				{
					bool show = c != ' ';
					if (show)
					{
						hidden.Remove(symHash[i][k]);
					}
					else
					{
						hidden.Add(symHash[i][k]);
					}
					if (slot >= 0 && gpu != null)
					{
						gpu.SetVisible(slot, show);
						dirty = true;
					}
				}
				if (c != ' ')
				{
					soc = soc ?? kbac.GetComponent<SymbolOverrideController>() ?? kbac.SetupSymbolOverriding();
					KAnim.Build.Symbol source = build?.GetSymbol(new KAnimHashedString(Kanim2Bindings.GlyphName(bd, c)));
					if (source != null)
					{
						soc.AddSymbolOverride(new HashedString(bd.Symbols[k]), source, Kanim2Params.SwapPriority);
					}
					else
					{
						soc.RemoveSymbolOverride(new HashedString(bd.Symbols[k]), Kanim2Params.SwapPriority);
					}
				}
				lc[k] = c;
				Kanim2Params.DigitWrites++;
				Kanim2Params.CountWrite();
			}
			return dirty;
		}
	}

	/// <summary>Keeps <see cref="Kanim2Params.FxLive"/> right however an effect dies (its own end, the condition, the
	/// entity's death).</summary>
	internal sealed class Kanim2FxLife : MonoBehaviour
	{
		private void Awake()
		{
			Kanim2Params.FxLive++;
		}

		private void OnDestroy()
		{
			Kanim2Params.FxLive--;
		}
	}
}
