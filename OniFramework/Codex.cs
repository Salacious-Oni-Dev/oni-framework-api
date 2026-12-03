using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using STRINGS;
using UnityEngine;

namespace OniFramework
{
	/// <summary>An amount of one element or item in a <see cref="CodexConversionInfo"/>.</summary>
	public sealed class CodexAmount
	{
		/// <summary>An element id (<c>SimHashes</c> name, e.g. "Oxygen") or a prefab id.</summary>
		public string Tag { get; private set; }

		/// <summary>kg (or units); per second when the conversion is <c>PerSecond</c>.</summary>
		public float Amount { get; private set; }

		public CodexAmount(string tag, float amount)
		{
			Tag = tag;
			Amount = amount;
		}
	}

	/// <summary>One block of a mod page's body, after its title and text.</summary>
	public sealed class CodexSection
	{
		public enum SectionKind { Text, Heading, Image, Link }

		public SectionKind Kind { get; private set; }

		/// <summary>A string key or literal text (Text, Heading, Link), or a sprite id (Image).</summary>
		public string Value { get; private set; }

		/// <summary>The link id a Link section opens; null for the other kinds.</summary>
		public string LinkId { get; private set; }

		private CodexSection(SectionKind kind, string value, string linkId = null)
		{
			Kind = kind;
			Value = value;
			LinkId = linkId;
		}

		public static CodexSection Text(string keyOrText) => new CodexSection(SectionKind.Text, keyOrText);

		public static CodexSection Heading(string keyOrText) => new CodexSection(SectionKind.Heading, keyOrText);

		/// <summary>A sprite by id: the game's, or one a mod added with <see cref="ModSprites"/>.</summary>
		public static CodexSection Image(string spriteId) => new CodexSection(SectionKind.Image, spriteId);

		/// <summary>
		/// A clickable line of text that opens <paramref name="linkId"/>: a codex page id, or an id
		/// under a scheme a mod registered with <see cref="Codex.RegisterLinkScheme"/>, which then
		/// handles the click instead of the codex.
		/// </summary>
		public static CodexSection Link(string textKeyOrText, string linkId) =>
			new CodexSection(SectionKind.Link, textKeyOrText, linkId);
	}

	/// <summary>Sections a mod adds to the end of a codex page it did not make (<see cref="Codex.AddToEntry"/>).</summary>
	public sealed class CodexEntryAdditionInfo
	{
		/// <summary>The page's codex id, as <see cref="Codex.ElementEntryId"/> gives it for an element.</summary>
		public string EntryId { get; internal set; }
		public IList<CodexSection> Sections { get; internal set; }
	}

	public sealed class CodexCategoryInfo
	{
		public string Id { get; internal set; }
		public string TitleKey { get; internal set; }
		public string SpriteId { get; internal set; }
	}

	public sealed class CodexPageInfo
	{
		public string Id { get; internal set; }
		public string CategoryId { get; internal set; }
		public string TitleKey { get; internal set; }
		public string BodyKey { get; internal set; }
		public string SpriteId { get; internal set; }
		public IList<CodexSection> Sections { get; internal set; }
	}

	public sealed class CodexSystemInfo
	{
		public string Id { get; internal set; }
		public string TitleKey { get; internal set; }
		public string BodyKey { get; internal set; }
		public string SpriteId { get; internal set; }

		/// <summary>Free-form grouping (the Project Navigator's systems ledger groups by it); may be null.</summary>
		public string Domain { get; internal set; }
	}

	public sealed class CodexConversionInfo
	{
		public string TitleKey { get; internal set; }
		public IList<CodexAmount> Inputs { get; internal set; }
		public IList<CodexAmount> Outputs { get; internal set; }

		/// <summary>The building or entity that runs it, or null for a system's own conversion.</summary>
		public string ConverterPrefabId { get; internal set; }

		/// <summary>The <see cref="CodexSystemInfo"/> it belongs to, or null.</summary>
		public string SystemId { get; internal set; }

		public bool PerSecond { get; internal set; }

		internal bool InManualRegistry;
	}

	/// <summary>
	/// The in-game encyclopedia (codex) for any mod: categories, pages, simulation systems and
	/// the conversions between elements, held as ONE in-memory model that the codex reads and that
	/// other readers (the planned in-game Project Navigator window) read too.
	///
	/// WHY THIS EXISTS. Mods must be able to put their elements, conversions and systems in the
	/// codex through the API. Vanilla
	/// already generates a page for every element, including ones added with
	/// <see cref="ElementRegistry"/>, and shows "Consumed by / Produced by" panels on it; what it
	/// lacks is a way in for pages of a mod's own and for conversions no building config declares.
	///
	/// DATA FIRST. Every Add only records; the lists below are the model, readable at any time.
	/// The codex is one adapter over them, applied each time the game builds the codex.
	///
	/// HOW IT REACHES THE CODEX -- one patched method, <c>CodexCache.CodexCacheInit</c>, which
	/// <c>ManagementMenu</c> calls on every game load:
	///   * A conversion with at most one input and one output, run by a building, goes into
	///     vanilla's own <c>ManualCodexConversionRegistry</c>, which needs no patch at all.
	///   * That registry carries ONE input and ONE output per row and resolves its converter with
	///     <c>Assets.GetPrefab</c>, so it cannot carry a conversion with several inputs or outputs,
	///     nor a system's conversion that no building runs (<c>CodexConversionPanel</c> dereferences
	///     its converter unguarded). Those are added to vanilla's
	///     element map (<c>CodexEntryGenerator_Elements.GetElementEntryContext</c>, built once per
	///     process) by a PREFIX on CodexCacheInit, before vanilla renders the element pages from it.
	///     A system's conversion is shown with an inactive stand-in object named after the system,
	///     so the panel has its converter and a click on it opens the system's page.
	///   * Categories, pages and system pages are added by a POSTFIX on the same method, and
	///     after them the sections mods add to pages they did not make (<see cref="AddToEntry"/>,
	///     <see cref="AddToElementPages"/>).
	/// A link under a scheme a mod registered (<see cref="RegisterLinkScheme"/>) needs a second
	/// patch, a prefix on <c>TextLinkHandler.OnPointerClick</c>: vanilla sends every link click to
	/// the codex (an id it has no page for opens PAGENOTFOUND), and its only other way out is a
	/// per-text field (<c>overrideLinkAction</c>), not one a mod can set for every page. It is
	/// installed by the first RegisterLinkScheme.
	/// The patch is installed by the first Add, so a game where no mod uses the codex patches
	/// nothing.
	///
	/// TITLES AND TEXT are string keys (see <see cref="Localisation"/>), or literal text when no
	/// string has that key, and are read when the codex is built, so translations apply.
	///
	/// TIMING. Call from <c>OnLoad</c> or any time before a game loads. A page or system added
	/// while a game is running appears from the next load.
	/// </summary>
	public static class Codex
	{
		/// <summary>The category every <see cref="AddSystem"/> page goes in.</summary>
		public const string SystemsCategoryId = "SIMSYSTEMS";

		private static readonly List<CodexCategoryInfo> categories = new List<CodexCategoryInfo>();
		private static readonly List<CodexPageInfo> pages = new List<CodexPageInfo>();
		private static readonly List<CodexSystemInfo> systems = new List<CodexSystemInfo>();
		private static readonly List<CodexConversionInfo> conversions = new List<CodexConversionInfo>();
		private static readonly List<CodexEntryAdditionInfo> additions = new List<CodexEntryAdditionInfo>();
		private static readonly List<Func<Element, CodexSection[]>> elementPageAdditions = new List<Func<Element, CodexSection[]>>();
		private static readonly List<KeyValuePair<string, Func<string, bool>>> linkSchemes = new List<KeyValuePair<string, Func<string, bool>>>();
		private static bool linkPatchInstalled;

		private static readonly Dictionary<string, GameObject> standIns = new Dictionary<string, GameObject>();
		private static CodexEntryGenerator_Elements.ElementEntryContext contextFilled;
		private static int contextFilledCount;
		private static bool installed;

		public static IList<CodexCategoryInfo> Categories => categories.AsReadOnly();
		public static IList<CodexPageInfo> Pages => pages.AsReadOnly();
		public static IList<CodexSystemInfo> Systems => systems.AsReadOnly();
		public static IList<CodexConversionInfo> Conversions => conversions.AsReadOnly();
		public static IList<CodexEntryAdditionInfo> EntryAdditions => additions.AsReadOnly();

		/// <summary>
		/// A top-level category on the codex home page. Ids are codex link ids (upper case, no
		/// underscores; normalised here). A second call with the same id replaces the first; an id
		/// the codex already has (a vanilla category) is left as it is, and pages can be added to
		/// it without calling this.
		/// </summary>
		public static void AddCategory(string categoryId, string titleKey, string spriteId = null)
		{
			string id = LinkId(categoryId);
			if (id == null)
			{
				FrameworkLog.Error("Codex: AddCategory needs an id");
				return;
			}
			categories.RemoveAll(c => c.Id == id);
			categories.Add(new CodexCategoryInfo { Id = id, TitleKey = titleKey, SpriteId = spriteId });
			Install();
		}

		/// <summary>
		/// A page in <paramref name="categoryId"/> (a mod category, the systems category or a
		/// vanilla one such as "ELEMENTS"): a title, a body, an optional picture at the top, then
		/// <paramref name="sections"/> in order. A second page with the same id replaces the first;
		/// replacing a page the game itself made is allowed and logged.
		/// </summary>
		public static void AddPage(string pageId, string categoryId, string titleKey, string bodyKey,
			string spriteId = null, params CodexSection[] sections)
		{
			string id = LinkId(pageId);
			string category = LinkId(categoryId);
			if (id == null || category == null)
			{
				FrameworkLog.Error("Codex: AddPage needs a page id and a category id");
				return;
			}
			pages.RemoveAll(p => p.Id == id);
			pages.Add(new CodexPageInfo
			{
				Id = id,
				CategoryId = category,
				TitleKey = titleKey,
				BodyKey = bodyKey,
				SpriteId = spriteId,
				Sections = new List<CodexSection>(sections ?? new CodexSection[0]).AsReadOnly(),
			});
			Install();
		}

		/// <summary>
		/// A simulation system (combustion, refrigeration, hydrostatics...): a page in the
		/// <see cref="SystemsCategoryId"/> category with its text, every conversion that names it,
		/// and links to the elements those conversions touch.
		/// </summary>
		public static void AddSystem(string systemId, string titleKey, string bodyKey, string spriteId = null,
			string domain = null)
		{
			string id = LinkId(systemId);
			if (id == null)
			{
				FrameworkLog.Error("Codex: AddSystem needs an id");
				return;
			}
			systems.RemoveAll(s => s.Id == id);
			systems.Add(new CodexSystemInfo { Id = id, TitleKey = titleKey, BodyKey = bodyKey, SpriteId = spriteId, Domain = domain });
			Install();
		}

		/// <summary>
		/// A conversion of <paramref name="inputs"/> into <paramref name="outputs"/>, run by the
		/// building or entity <paramref name="converterPrefabId"/>, or by the system
		/// <paramref name="systemId"/>, or both (one of them is required). It shows under "Consumed
		/// by" on every input's page, under "Produced by" on every output's page, on the converter's
		/// page and on the system's page. Amounts are per second when <paramref name="perSecond"/>
		/// (shown per cycle, as vanilla shows its machines), otherwise per conversion.
		/// </summary>
		public static void AddConversion(string titleKey, CodexAmount[] inputs, CodexAmount[] outputs,
			string converterPrefabId = null, string systemId = null, bool perSecond = true)
		{
			if (string.IsNullOrEmpty(converterPrefabId) && string.IsNullOrEmpty(systemId))
			{
				FrameworkLog.Error("Codex: conversion '" + titleKey + "' names neither a converter nor a system");
				return;
			}
			if ((inputs == null || inputs.Length == 0) && (outputs == null || outputs.Length == 0))
			{
				FrameworkLog.Error("Codex: conversion '" + titleKey + "' has no inputs and no outputs");
				return;
			}
			conversions.Add(new CodexConversionInfo
			{
				TitleKey = titleKey,
				Inputs = new List<CodexAmount>(inputs ?? new CodexAmount[0]).AsReadOnly(),
				Outputs = new List<CodexAmount>(outputs ?? new CodexAmount[0]).AsReadOnly(),
				ConverterPrefabId = string.IsNullOrEmpty(converterPrefabId) ? null : converterPrefabId,
				SystemId = LinkId(systemId),
				PerSecond = perSecond,
			});
			Install();
		}

		/// <summary>
		/// Adds <paramref name="sections"/> to the end of the codex page <paramref name="entryId"/>, one the
		/// game or another mod made (an element's page: <see cref="ElementEntryId"/>). Calls add up, in
		/// order, and nothing a page already shows is changed. An id with no page when the codex is
		/// built is skipped with a warning.
		/// </summary>
		public static void AddToEntry(string entryId, params CodexSection[] sections)
		{
			string id = LinkId(entryId);
			if (id == null || sections == null || sections.Length == 0)
			{
				FrameworkLog.Error("Codex: AddToEntry needs a page id and at least one section");
				return;
			}
			additions.Add(new CodexEntryAdditionInfo { EntryId = id, Sections = new List<CodexSection>(sections).AsReadOnly() });
			Install();
		}

		/// <summary>
		/// Adds sections to EVERY element's codex page: <paramref name="sectionsFor"/> is asked once
		/// per element page each time the codex is built, and returns the sections for that element
		/// (null or none for no change). For a mod whose addition belongs on every element, so it
		/// needs neither the element list nor a hook of its own to call <see cref="AddToEntry"/> from.
		/// </summary>
		public static void AddToElementPages(Func<Element, CodexSection[]> sectionsFor)
		{
			if (sectionsFor == null)
			{
				FrameworkLog.Error("Codex: AddToElementPages needs a function");
				return;
			}
			elementPageAdditions.Add(sectionsFor);
			Install();
		}

		/// <summary>
		/// The codex page id of element <paramref name="element"/>: vanilla files each element's page
		/// under <c>element.id.ToString()</c> (<c>CodexEntryGenerator_Elements</c>) as
		/// <c>CodexCache.AddEntry</c> formats it. For an element added through
		/// <see cref="ElementRegistry"/> that is its enum name once the registry names it, otherwise
		/// the number.
		/// </summary>
		public static string ElementEntryId(SimHashes element) => CodexCache.FormatLinkID(element.ToString());

		/// <summary>
		/// Sends a click on any codex link whose id starts with <paramref name="prefix"/> to
		/// <paramref name="onClick"/> instead of the codex. The id arrives as the codex formats link ids
		/// (<c>CodexCache.FormatLinkID</c>: upper case, no underscores), prefix included, so a prefix
		/// is matched the same way. Return true when the click was handled; false lets the codex
		/// open the id as usual. A second call with the same prefix replaces the first.
		/// </summary>
		public static void RegisterLinkScheme(string prefix, Func<string, bool> onClick)
		{
			string key = LinkId(prefix);
			if (key == null || onClick == null)
			{
				FrameworkLog.Error("Codex: RegisterLinkScheme needs a prefix and a handler");
				return;
			}
			linkSchemes.RemoveAll(sc => sc.Key == key);
			linkSchemes.Add(new KeyValuePair<string, Func<string, bool>>(key, onClick));
			InstallLinkPatch();
		}

		/// <summary>The string with key <paramref name="keyOrText"/>, or the argument itself when no string has that key.</summary>
		public static string Resolve(string keyOrText)
		{
			if (string.IsNullOrEmpty(keyOrText))
			{
				return string.Empty;
			}
			StringEntry entry;
			return Strings.TryGet(keyOrText, out entry) ? entry.String : keyOrText;
		}

		private static string LinkId(string id) => string.IsNullOrEmpty(id) ? null : CodexCache.FormatLinkID(id);

		private static void Install()
		{
			if (installed)
			{
				return;
			}
			installed = true;
			// Declared in the patch table.
			if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(Codex).Assembly), typeof(CodexCache),
				nameof(CodexCache.CodexCacheInit), null, PatchKind.Prefix, typeof(Codex), nameof(CodexCacheInitPrefix),
				PatchFlags.Lazy))
			{
				FrameworkLog.Error("Codex: CodexCache.CodexCacheInit not found; mod codex content will not appear");
				return;
			}
			PatchTable.Declare(PatchTable.OwnerOf(typeof(Codex).Assembly), typeof(CodexCache),
				nameof(CodexCache.CodexCacheInit), null, PatchKind.Postfix, typeof(Codex), nameof(CodexCacheInitPostfix),
				PatchFlags.Lazy);
		}

		// ---- conversions: before vanilla renders the element pages ----------------------------

		// Not attributed: see the class summary.
		private static void CodexCacheInitPrefix()
		{
			try
			{
				AddConversionsToVanilla();
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Codex: adding conversions failed: " + e);
			}
		}

		// Vanilla's element map and its manual registry both live for the process, so each
		// conversion goes into them once; contextFilledCount is how many already have.
		private static void AddConversionsToVanilla()
		{
			if (contextFilledCount >= conversions.Count)
			{
				return;
			}
			// Built here a moment earlier than vanilla would build it in this same call.
			CodexEntryGenerator_Elements.ElementEntryContext context = CodexEntryGenerator_Elements.GetElementEntryContext();
			if (context != contextFilled)
			{
				contextFilled = context;
				contextFilledCount = 0;
			}
			for (int i = contextFilledCount; i < conversions.Count; i++)
			{
				CodexConversionInfo conversion = conversions[i];
				if (FitsManualRegistry(conversion))
				{
					if (!conversion.InManualRegistry)
					{
						AddToManualRegistry(conversion);
						conversion.InManualRegistry = true;
					}
					continue;
				}
				AddToContext(conversion, context);
			}
			contextFilledCount = conversions.Count;
		}

		// The no-patch path: vanilla's own registry, for the shape it can carry.
		private static bool FitsManualRegistry(CodexConversionInfo conversion) =>
			conversion.ConverterPrefabId != null && conversion.Inputs.Count <= 1 && conversion.Outputs.Count <= 1
			&& Assets.GetPrefab(conversion.ConverterPrefabId) != null;

		private static void AddToManualRegistry(CodexConversionInfo conversion)
		{
			Func<Tag, float, bool, string> format = conversion.PerSecond
				? (Func<Tag, float, bool, string>)((tag, amount, continuous) =>
					GameUtil.GetFormattedByTag(tag, amount, GameUtil.TimeSlice.PerCycle))
				: null;
			CodexAmount input = conversion.Inputs.Count == 1 ? conversion.Inputs[0] : null;
			CodexAmount output = conversion.Outputs.Count == 1 ? conversion.Outputs[0] : null;
			// A missing side is passed as a null tag, as vanilla's own telescopes do.
			ManualCodexConversionRegistry.AddConversion(
				input == null ? null : input.Tag, input == null ? 0f : input.Amount,
				conversion.ConverterPrefabId, 0f,
				output == null ? null : output.Tag, output == null ? 0f : output.Amount,
				Resolve(conversion.TitleKey), format, null, format);
		}

		private static void AddToContext(CodexConversionInfo conversion,
			CodexEntryGenerator_Elements.ElementEntryContext context)
		{
			GameObject converter = ConverterFor(conversion);
			if (converter == null)
			{
				FrameworkLog.Warn("Codex: conversion '" + conversion.TitleKey + "' skipped: converter '"
					+ conversion.ConverterPrefabId + "' is not a prefab");
				return;
			}
			CodexEntryGenerator_Elements.ConversionEntry entry = new CodexEntryGenerator_Elements.ConversionEntry
			{
				title = Resolve(conversion.TitleKey),
				prefab = converter,
				inSet = Usages(conversion.Inputs, conversion.PerSecond),
				outSet = Usages(conversion.Outputs, conversion.PerSecond),
			};
			// The same three keys vanilla's RegisterSingleEntry uses; a system's stand-in has no
			// page of its own to show it on (its system page lists it instead).
			if (conversion.ConverterPrefabId != null && entry.inSet.Count > 0 && entry.outSet.Count > 0)
			{
				context.usedMap.Add(converter.PrefabID(), entry);
			}
			foreach (ElementUsage usage in entry.inSet)
			{
				context.usedMap.Add(usage.tag, entry);
			}
			foreach (ElementUsage usage in entry.outSet)
			{
				context.madeMap.Add(usage.tag, entry);
			}
		}

		private static HashSet<ElementUsage> Usages(IList<CodexAmount> amounts, bool perSecond)
		{
			HashSet<ElementUsage> set = new HashSet<ElementUsage>();
			foreach (CodexAmount amount in amounts)
			{
				if (!string.IsNullOrEmpty(amount.Tag))
				{
					set.Add(new ElementUsage(amount.Tag, amount.Amount, perSecond));
				}
			}
			return set;
		}

		private static GameObject ConverterFor(CodexConversionInfo conversion)
		{
			if (conversion.ConverterPrefabId != null)
			{
				return Assets.GetPrefab(conversion.ConverterPrefabId);
			}
			return StandIn(conversion.SystemId);
		}

		// An inactive object that answers the three things CodexConversionPanel asks of its
		// converter: PrefabID(), whose name the panel looks up as the icon (so it is the system's
		// sprite id, falling back to the system id), GetProperName() (the system's title as a
		// link), and the click, which follows that link to the system's page. Kept for the
		// process, like vanilla's map.
		private static GameObject StandIn(string systemId)
		{
			GameObject standIn;
			if (standIns.TryGetValue(systemId, out standIn) && standIn != null)
			{
				return standIn;
			}
			CodexSystemInfo system = systems.Find(s => s.Id == systemId);
			standIn = new GameObject("CodexSystem_" + systemId);
			standIn.SetActive(false);
			UnityEngine.Object.DontDestroyOnLoad(standIn);
			standIn.AddComponent<KPrefabID>().PrefabTag =
				new Tag(system == null || string.IsNullOrEmpty(system.SpriteId) ? systemId : system.SpriteId);
			standIn.AddComponent<KSelectable>().entityName =
				UI.FormatAsLink(system == null ? systemId : Resolve(system.TitleKey), systemId);
			standIns[systemId] = standIn;
			return standIn;
		}

		// ---- pages: after vanilla has built the codex ----------------------------------------

		private static void CodexCacheInitPostfix()
		{
			try
			{
				AddPagesToVanilla();
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Codex: adding pages failed: " + e);
			}
			try
			{
				AddToVanillaEntries();
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Codex: adding sections to existing pages failed: " + e);
			}
		}

		// After the pages, so an addition can also go on a mod's own page.
		private static void AddToVanillaEntries()
		{
			foreach (CodexEntryAdditionInfo addition in additions)
			{
				CodexEntry entry;
				if (!CodexCache.entries.TryGetValue(addition.EntryId, out entry))
				{
					FrameworkLog.Warn("Codex: no page " + addition.EntryId + " to add sections to");
					continue;
				}
				Append(entry, addition.Sections);
			}
			if (elementPageAdditions.Count == 0)
			{
				return;
			}
			foreach (Element element in ElementLoader.elements)
			{
				CodexEntry entry;
				if (element == null || !CodexCache.entries.TryGetValue(ElementEntryId(element.id), out entry))
				{
					continue;
				}
				foreach (Func<Element, CodexSection[]> sectionsFor in elementPageAdditions)
				{
					CodexSection[] sections;
					try
					{
						sections = sectionsFor(element);
					}
					catch (Exception e)
					{
						FrameworkLog.Error("Codex: an element-page addition failed for " + element.id + ": " + e.Message);
						continue;
					}
					if (sections != null && sections.Length > 0)
					{
						Append(entry, sections);
					}
				}
			}
		}

		private static void Append(CodexEntry entry, IList<CodexSection> sections)
		{
			List<ICodexWidget> body = new List<ICodexWidget> { new CodexSpacer() };
			foreach (CodexSection section in sections)
			{
				AddSection(body, section);
			}
			entry.contentContainers.Add(new ContentContainer(body, ContentContainer.ContentLayout.Vertical));
		}

		// ---- link schemes: a click on a registered id goes to its handler --------------------

		private static void InstallLinkPatch()
		{
			if (linkPatchInstalled)
			{
				return;
			}
			linkPatchInstalled = true;
			// Declared in the patch table.
			if (!PatchTable.Declare(PatchTable.OwnerOf(typeof(Codex).Assembly), typeof(TextLinkHandler),
				nameof(TextLinkHandler.OnPointerClick), null, PatchKind.Prefix, typeof(Codex), nameof(OnPointerClickPrefix),
				PatchFlags.Lazy))
			{
				FrameworkLog.Error("Codex: TextLinkHandler.OnPointerClick not found; registered link schemes will open PAGENOTFOUND");
			}
		}

		// The same link lookup as vanilla's OnPointerClick; true runs vanilla, false means a
		// registered scheme took the click. Not attributed: see the class summary.
		private static bool OnPointerClickPrefix(UnityEngine.EventSystems.PointerEventData eventData, LocText ___text)
		{
			if (eventData == null || eventData.button != 0 || ___text == null || !___text.AllowLinks)
			{
				return true;
			}
			int index = TMPro.TMP_TextUtilities.FindIntersectingLink(___text, KInputManager.GetMousePos(), null);
			if (index == -1)
			{
				return true;
			}
			string id = CodexCache.FormatLinkID(___text.textInfo.linkInfo[index].GetLinkID());
			foreach (KeyValuePair<string, Func<string, bool>> scheme in linkSchemes)
			{
				if (!id.StartsWith(scheme.Key, StringComparison.Ordinal))
				{
					continue;
				}
				try
				{
					return !scheme.Value(id);
				}
				catch (Exception e)
				{
					FrameworkLog.Error("Codex: the link handler for " + scheme.Key + " failed on " + id + ": " + e.Message);
					return false;
				}
			}
			return true;
		}

		private static void AddPagesToVanilla()
		{
			CategoryEntry home = CodexCache.entries.TryGetValue(CodexCache.FormatLinkID("HOME"), out CodexEntry h)
				? h as CategoryEntry : null;

			List<CodexCategoryInfo> allCategories = new List<CodexCategoryInfo>(categories);
			if (systems.Count > 0 && !allCategories.Exists(c => c.Id == SystemsCategoryId))
			{
				allCategories.Add(new CodexCategoryInfo { Id = SystemsCategoryId, TitleKey = "Systems" });
			}
			foreach (CodexCategoryInfo category in allCategories)
			{
				if (CodexCache.entries.ContainsKey(category.Id))
				{
					// A category the game (or another mod) already has: pages go into it as it is.
					continue;
				}
				CategoryEntry entry = CodexEntryGenerator.GenerateCategoryEntry(category.Id, Resolve(category.TitleKey),
					new Dictionary<string, CodexEntry>(), ModSprites.Get(category.SpriteId));
				if (home != null)
				{
					home.entriesInCategory.Add(entry);
				}
			}

			foreach (CodexPageInfo page in pages)
			{
				List<ContentContainer> containers = new List<ContentContainer>();
				string title = Resolve(page.TitleKey);
				CodexEntryGenerator.GenerateTitleContainers(title, containers);
				List<ICodexWidget> body = new List<ICodexWidget>();
				AddImage(body, page.SpriteId);
				body.Add(new CodexText(Resolve(page.BodyKey)));
				foreach (CodexSection section in page.Sections)
				{
					AddSection(body, section);
				}
				containers.Add(new ContentContainer(body, ContentContainer.ContentLayout.Vertical));
				AddPage(page.Id, page.CategoryId, title, page.SpriteId, containers);
			}

			foreach (CodexSystemInfo system in systems)
			{
				List<ContentContainer> containers = new List<ContentContainer>();
				string title = Resolve(system.TitleKey);
				CodexEntryGenerator.GenerateTitleContainers(title, containers);
				List<ICodexWidget> body = new List<ICodexWidget>();
				AddImage(body, system.SpriteId);
				body.Add(new CodexText(Resolve(system.BodyKey)));
				containers.Add(new ContentContainer(body, ContentContainer.ContentLayout.Vertical));
				AddSystemConversions(system, containers);
				AddPage(system.Id, SystemsCategoryId, title, system.SpriteId, containers);
			}
		}

		private static void AddSystemConversions(CodexSystemInfo system, List<ContentContainer> containers)
		{
			List<ICodexWidget> panels = new List<ICodexWidget>();
			List<string> touched = new List<string>();
			foreach (CodexConversionInfo conversion in conversions)
			{
				if (conversion.SystemId != system.Id)
				{
					continue;
				}
				GameObject converter = ConverterFor(conversion);
				if (converter == null)
				{
					continue;
				}
				HashSet<ElementUsage> ins = Usages(conversion.Inputs, conversion.PerSecond);
				HashSet<ElementUsage> outs = Usages(conversion.Outputs, conversion.PerSecond);
				panels.Add(new CodexConversionPanel(Resolve(conversion.TitleKey), new List<ElementUsage>(ins).ToArray(),
					new List<ElementUsage>(outs).ToArray(), converter));
				foreach (CodexAmount amount in conversion.Inputs)
				{
					if (!touched.Contains(amount.Tag)) touched.Add(amount.Tag);
				}
				foreach (CodexAmount amount in conversion.Outputs)
				{
					if (!touched.Contains(amount.Tag)) touched.Add(amount.Tag);
				}
			}
			if (panels.Count == 0)
			{
				return;
			}
			ContentContainer panelContainer = new ContentContainer(panels, ContentContainer.ContentLayout.Vertical);
			containers.Add(new ContentContainer(new List<ICodexWidget>
			{
				new CodexSpacer(),
				new CodexCollapsibleHeader(Resolve("Conversions"), panelContainer),
			}, ContentContainer.ContentLayout.Vertical));
			containers.Add(panelContainer);

			List<ICodexWidget> links = new List<ICodexWidget> { new CodexSpacer(), new CodexText(Resolve("Elements"), CodexTextStyle.Subtitle) };
			foreach (string tag in touched)
			{
				links.Add(new CodexText(new Tag(tag).ProperName()));
			}
			containers.Add(new ContentContainer(links, ContentContainer.ContentLayout.Vertical));
		}

		private static void AddImage(List<ICodexWidget> body, string spriteId)
		{
			Sprite sprite = ModSprites.Get(spriteId);
			if (sprite != null)
			{
				body.Add(new CodexImage((int)sprite.rect.width, (int)sprite.rect.height, sprite));
			}
		}

		private static void AddSection(List<ICodexWidget> body, CodexSection section)
		{
			switch (section.Kind)
			{
				case CodexSection.SectionKind.Heading:
					body.Add(new CodexSpacer());
					body.Add(new CodexText(Resolve(section.Value), CodexTextStyle.Subtitle));
					break;
				case CodexSection.SectionKind.Image:
					AddImage(body, section.Value);
					break;
				case CodexSection.SectionKind.Link:
					// Body style: the only CodexText style whose label allows links (Klei's CodexText).
					body.Add(new CodexText(UI.FormatAsLink(Resolve(section.Value), section.LinkId), CodexTextStyle.Body));
					break;
				default:
					body.Add(new CodexText(Resolve(section.Value)));
					break;
			}
		}

		private static void AddPage(string id, string categoryId, string title, string spriteId, List<ContentContainer> containers)
		{
			// The codex is rebuilt from nothing each load, so an entry already here is the game's
			// or another mod's.
			if (Remove(id) != null)
			{
				FrameworkLog.Warn("Codex: page " + id + " replaces an existing codex page");
			}
			CodexEntry entry = new CodexEntry(categoryId, containers, title)
			{
				parentId = categoryId,
				icon = ModSprites.Get(spriteId),
			};
			// AddEntry files it under parentId's category when that category exists.
			CodexCache.AddEntry(id, entry);
		}

		// Takes an entry out of the codex and out of its category, so the id can be added again
		// (AddEntry treats a duplicate as an error, which ONI's crash reporter treats as a crash).
		private static CodexEntry Remove(string id)
		{
			CodexEntry old;
			if (!CodexCache.entries.TryGetValue(id, out old))
			{
				return null;
			}
			CodexCache.entries.Remove(id);
			CodexEntry parent;
			if (!string.IsNullOrEmpty(old.parentId) && CodexCache.entries.TryGetValue(old.parentId, out parent)
				&& parent is CategoryEntry)
			{
				((CategoryEntry)parent).entriesInCategory.Remove(old);
			}
			return old;
		}
	}
}
