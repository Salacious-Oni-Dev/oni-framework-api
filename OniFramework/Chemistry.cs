using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace OniFramework
{
	/// <summary>
	/// The result of a reaction registration or an <see cref="Chemistry.Apply(string, ChemMass[], int, float, double, ChemMass[], out ChemApplyResult)"/>.
	/// Every value from <see cref="Ok"/> up is the SimDLL's own <c>ChemResult</c> wire value
	/// (abi/sim_abi_ext.h, append only); <see cref="Unavailable"/> is this facade's, for a SimDLL
	/// without chemistry (stock, or a custom build without the chemistry exports), and never crosses the wire.
	/// </summary>
	public enum ChemResult
	{
		Unavailable = -1,
		Ok = 0,
		/// <summary>A short payload, a null pointer, or a non-finite or negative argument.</summary>
		BadPayload = 1,
		/// <summary>A term count out of range, a kg at or below 0, or a species twice on one side.</summary>
		BadTerms = 2,
		/// <summary>Reactant kg and product kg differ by more than <see cref="Chemistry.BalanceTolerance"/>.</summary>
		Unbalanced = 3,
		/// <summary><see cref="Chemistry.MaxReactions"/> rows already.</summary>
		TableFull = 4,
		/// <summary>Apply: no row with that id.</summary>
		UnknownReaction = 5,
		/// <summary>Apply: a term's species is not in the element table.</summary>
		UnknownElement = 6,
		/// <summary>Apply: a term's species has no formation enthalpy (see <see cref="Chemistry.RegisterSpecies"/>).</summary>
		UnsetEnthalpy = 7,
		/// <summary>Apply: a reactant is missing from the inputs, or there is too little of it.</summary>
		ShortInput = 8,
		/// <summary>Apply: the products carry no heat capacity.</summary>
		NoHeatCapacity = 9,
		/// <summary>Apply: the products would be at or below 0 K -- the caller has not supplied the energy.</summary>
		EnergyDeficit = 10,
		/// <summary>Apply: the output array is shorter than the row.</summary>
		SmallOutput = 11,
		/// <summary>A solute lane: the lane is outside 0..<see cref="Chemistry.SoluteLanes"/>-1,
		/// or its species already holds another lane.</summary>
		BadLane = 12,
		/// <summary>A reaction row: an unknown <see cref="ChemReactionKind"/>, or an
		/// Interface row without a positive <see cref="ChemReaction.RateKgPerSecond"/>.</summary>
		BadKind = 13,
	}

	/// <summary>
	/// What runs a reaction row (the wire value is <c>ext::ChemReactionKind</c>).
	/// </summary>
	public enum ChemReactionKind
	{
		/// <summary>Run only by a caller, through <see cref="Chemistry.Apply(string, ChemMass[], float, double, ChemMass[], out ChemApplyResult)"/>:
		/// a building's own storage. M1's meaning, and the default.</summary>
		Direct = 0,
		/// <summary>Run by the SimDLL's cell pass inside ONE solvent cell, to completion of the
		/// limiting reactant: every reactant is a solute lane (<see cref="Chemistry.RegisterSoluteLane"/>)
		/// or the cell's solvent element, every product a lane, the solvent, or a SOLID element
		/// (debris in the cell, only while the game sees the cell).</summary>
		InSolution = 1,
		/// <summary>Run by the cell pass across a face: reactant 0 is the element of cell A (a liquid
		/// or a gas), the rest are lanes or the solvent of the face-adjacent solvent cell B, and
		/// every product goes into B. <see cref="ChemReaction.RateKgPerSecond"/> kg of extent per
		/// second per shared face; cell A is never taken below the sim's <c>ChemInterfaceFloorKg</c>.</summary>
		Interface = 2,
	}

	/// <summary>A solvent cell's acid-base class, derived on read from its solute lanes
	/// (<see cref="Chemistry.PhClass"/>); nothing is saved.</summary>
	public enum ChemPhClass
	{
		/// <summary>Not a solution: the cell's element is not a solvent, or the SimDLL has no cell chemistry.</summary>
		None = 0,
		Neutral = 1,
		Acidic = 2,
		Basic = 3,
	}

	/// <summary>
	/// One species, its mass and its temperature: the managed copy of <c>OniChemMass</c>
	/// (abi/sim_ext_api.h, pinned there at 12 bytes). Blittable, so an array of these is handed to
	/// the SimDLL pinned, with no marshalling copy.
	/// </summary>
	[StructLayout(LayoutKind.Explicit, Size = 12)]
	public struct ChemMass
	{
		[FieldOffset(0)] public SimHashes Element;
		[FieldOffset(4)] public float Kg;
		[FieldOffset(8)] public float TemperatureK;

		public ChemMass(SimHashes element, float kg, float temperatureK)
		{
			Element = element;
			Kg = kg;
			TemperatureK = temperatureK;
		}

		public override string ToString()
		{
			return Element + " " + Kg.ToString("G6") + " kg at " + TemperatureK.ToString("F2") + " K";
		}
	}

	/// <summary>
	/// What one apply did: the managed copy of <c>OniChemApplySummary</c> (abi/sim_ext_api.h, 40
	/// bytes). Every field after <see cref="Status"/> is 0 unless the status is
	/// <see cref="ChemResult.Ok"/>.
	/// </summary>
	[StructLayout(LayoutKind.Explicit, Size = 40)]
	public struct ChemApplyResult
	{
		[FieldOffset(0)] public ChemResult Status;
		/// <summary>The output's first <c>ReactantCount</c> entries are the reactants consumed.</summary>
		[FieldOffset(4)] public int ReactantCount;
		/// <summary>The next <c>ProductCount</c> entries are the products made, all at one temperature.</summary>
		[FieldOffset(8)] public int ProductCount;
		[FieldOffset(12)] private int reserved;
		/// <summary>dH of this extent, J: products' kg * hf minus reactants'. Negative is exothermic.</summary>
		[FieldOffset(16)] public double EnthalpyJ;
		/// <summary>DrivenJ - EnthalpyJ: the sensible heat the products carried away, J.</summary>
		[FieldOffset(24)] public double HeatJ;
		/// <summary>The energy the caller supplied, echoed, J.</summary>
		[FieldOffset(32)] public double DrivenJ;

		public bool Ok
		{
			get { return Status == ChemResult.Ok; }
		}

		public override string ToString()
		{
			if (!Ok)
			{
				return Status.ToString();
			}
			return ReactantCount + " -> " + ProductCount + ", dH " + EnthalpyJ.ToString("G6") + " J, heat "
				+ HeatJ.ToString("G6") + " J, driven " + DrivenJ.ToString("G6") + " J";
		}
	}

	/// <summary>One term of a reaction row: a species and its kilograms per kilogram of extent.</summary>
	public struct ChemTerm
	{
		public SimHashes Element;
		public float KgPerExtent;

		public ChemTerm(SimHashes element, float kgPerExtent)
		{
			Element = element;
			KgPerExtent = kgPerExtent;
		}

		public override string ToString()
		{
			return KgPerExtent.ToString("G7") + " " + Element;
		}
	}

	/// <summary>One term of a reaction written in moles, for <see cref="ChemReaction.TryFromMoles"/>.</summary>
	public struct ChemMoles
	{
		public SimHashes Element;
		public double Moles;

		public ChemMoles(SimHashes element, double moles)
		{
			Element = element;
			Moles = moles;
		}
	}

	/// <summary>One component of a solution species, for <see cref="ChemSpecies.Solution"/>.</summary>
	public struct ChemComponent
	{
		/// <summary>Kilograms of this component per kilogram of the solution.</summary>
		public double MassFraction;
		/// <summary>Standard enthalpy of formation, J/mol, in the phase it has in the solution.</summary>
		public double FormationEnthalpyJPerMol;
		/// <summary>The REAL molecular mass, g/mol (H2O 18.015, NaOH 39.997).</summary>
		public double MolecularMassGPerMol;

		public ChemComponent(double massFraction, double formationEnthalpyJPerMol,
			double molecularMassGPerMol)
		{
			MassFraction = massFraction;
			FormationEnthalpyJPerMol = formationEnthalpyJPerMol;
			MolecularMassGPerMol = molecularMassGPerMol;
		}
	}

	/// <summary>
	/// What the reaction table needs to know about one element: its standard enthalpy of
	/// formation (the heat of every reaction it takes part in comes from these, by Hess), and
	/// optionally its acid/base equivalents. Immutable; build one with <see cref="Pure"/>,
	/// <see cref="Solution"/> or <see cref="PerKg"/>.
	///
	/// THE SIM STORES J PER KG, because a cell holds kilograms. The per-mole forms are converted
	/// with the REAL molecular mass, never Klei's <c>Element.molarMass</c>, which is ATOMIC for the
	/// diatomic gases (Klei's O2 at 15.9994): a pure species with no explicit mass takes
	/// <see cref="MaterialPropertyRegistry.TryGetMolecularMassGPerMol"/>'s, and registering one the
	/// registry does not hold is refused rather than guessed.
	/// </summary>
	public sealed class ChemSpecies
	{
		private readonly ChemComponent[] components;

		private ChemSpecies(double jPerMol, double gPerMol, double jPerKg, ChemComponent[] components,
			bool hasAcidBase, float acidBaseEquivalentsPerKg, bool strong)
		{
			FormationEnthalpyJPerMol = jPerMol;
			MolecularMassGPerMol = gPerMol;
			FormationEnthalpyJPerKgGiven = jPerKg;
			this.components = components;
			HasAcidBase = hasAcidBase;
			AcidBaseEquivalentsPerKg = acidBaseEquivalentsPerKg;
			StrongAcidBase = strong;
		}

		/// <summary>
		/// A pure substance: <paramref name="formationEnthalpyJPerMol"/> in this element's phase
		/// (liquid water -285830, gaseous water -241826; an element in its standard state is 0).
		/// <paramref name="molecularMassGPerMol"/> 0 takes the real mass from
		/// <see cref="MaterialPropertyRegistry"/> when the species is registered.
		/// </summary>
		public static ChemSpecies Pure(double formationEnthalpyJPerMol, double molecularMassGPerMol = 0.0)
		{
			if (double.IsNaN(formationEnthalpyJPerMol) || double.IsInfinity(formationEnthalpyJPerMol))
			{
				throw new ArgumentOutOfRangeException("formationEnthalpyJPerMol");
			}
			if (!(molecularMassGPerMol >= 0.0) || double.IsInfinity(molecularMassGPerMol))
			{
				throw new ArgumentOutOfRangeException("molecularMassGPerMol");
			}
			return new ChemSpecies(formationEnthalpyJPerMol, molecularMassGPerMol, double.NaN, null,
				false, 0f, false);
		}

		/// <summary>
		/// A solution, Klei's one-element-per-concentration pattern (SaltWater, Brine,
		/// CausticSolution): J/kg = sum over components of fraction * hf / M. The fractions must
		/// sum to 1 within 1e-4. The enthalpy of mixing is not in it; at the concentrations ONI
		/// elements represent it is a few percent of the components' and, being on both sides of
		/// any row that only passes the solution through, it cancels there.
		/// </summary>
		public static ChemSpecies Solution(params ChemComponent[] components)
		{
			if (components == null || components.Length == 0)
			{
				throw new ArgumentException("A solution needs at least one component.", "components");
			}
			double sum = 0.0;
			double jPerKg = 0.0;
			foreach (ChemComponent c in components)
			{
				if (!(c.MassFraction > 0.0) || !(c.MolecularMassGPerMol > 0.0)
					|| double.IsNaN(c.FormationEnthalpyJPerMol) || double.IsInfinity(c.FormationEnthalpyJPerMol)
					|| double.IsInfinity(c.MassFraction) || double.IsInfinity(c.MolecularMassGPerMol))
				{
					throw new ArgumentException("Every component needs a fraction > 0, a mass > 0 and a "
						+ "finite enthalpy.", "components");
				}
				sum += c.MassFraction;
				jPerKg += c.MassFraction * c.FormationEnthalpyJPerMol * 1000.0 / c.MolecularMassGPerMol;
			}
			if (Math.Abs(sum - 1.0) > 1e-4)
			{
				throw new ArgumentException("The mass fractions sum to " + sum.ToString("G6")
					+ ", not 1.", "components");
			}
			return new ChemSpecies(double.NaN, 0.0, jPerKg, (ChemComponent[])components.Clone(),
				false, 0f, false);
		}

		/// <summary>A species whose formation enthalpy the caller already has per kilogram.</summary>
		public static ChemSpecies PerKg(double formationEnthalpyJPerKg)
		{
			if (double.IsNaN(formationEnthalpyJPerKg) || double.IsInfinity(formationEnthalpyJPerKg))
			{
				throw new ArgumentOutOfRangeException("formationEnthalpyJPerKg");
			}
			return new ChemSpecies(double.NaN, 0.0, formationEnthalpyJPerKg, null, false, 0f, false);
		}

		/// <summary>
		/// A copy carrying <c>chem.acid_base</c>: equivalents of H+ per kilogram (negative for OH-:
		/// 5.01 % NaOH is -1.2525) and whether the acid or base is strong. The SimDLL's cell
		/// chemistry pass derives a cell's pH class from it.
		/// </summary>
		public ChemSpecies WithAcidBase(float equivalentsPerKg, bool strong)
		{
			if (float.IsNaN(equivalentsPerKg) || float.IsInfinity(equivalentsPerKg))
			{
				throw new ArgumentOutOfRangeException("equivalentsPerKg");
			}
			return new ChemSpecies(FormationEnthalpyJPerMol, MolecularMassGPerMol,
				FormationEnthalpyJPerKgGiven, components, true, equivalentsPerKg, strong);
		}

		/// <summary>J/mol for a <see cref="Pure"/> species; NaN otherwise.</summary>
		public double FormationEnthalpyJPerMol { get; }

		/// <summary>The explicit g/mol a <see cref="Pure"/> species was given; 0 when it takes the registry's.</summary>
		public double MolecularMassGPerMol { get; }

		/// <summary>J/kg for a <see cref="Solution"/> or <see cref="PerKg"/> species; NaN for a pure one.</summary>
		public double FormationEnthalpyJPerKgGiven { get; }

		/// <summary>A solution's components, or an empty list.</summary>
		public IReadOnlyList<ChemComponent> Components
		{
			get { return components == null ? Array.Empty<ChemComponent>() : Array.AsReadOnly(components); }
		}

		public bool HasAcidBase { get; }
		public float AcidBaseEquivalentsPerKg { get; }
		public bool StrongAcidBase { get; }

		internal bool TryResolveJPerKg(SimHashes id, out double jPerKg, out string why)
		{
			why = null;
			if (!double.IsNaN(FormationEnthalpyJPerKgGiven))
			{
				jPerKg = FormationEnthalpyJPerKgGiven;
				return true;
			}
			double gPerMol = MolecularMassGPerMol;
			if (!(gPerMol > 0.0))
			{
				if (!MaterialPropertyRegistry.TryGetMolecularMassGPerMol(id, out float registered)
					|| !(registered > 0f))
				{
					jPerKg = 0.0;
					why = "it has no real molecular mass: MaterialPropertyRegistry holds none for it, "
						+ "and ChemSpecies.Pure was not given one (Klei's Element.molarMass is atomic "
						+ "for diatomic gases, so it is never used)";
					return false;
				}
				gPerMol = registered;
			}
			jPerKg = FormationEnthalpyJPerMol * 1000.0 / gPerMol;
			return true;
		}
	}

	/// <summary>
	/// One reaction row: reactants and products in kilograms per kilogram of extent, so mass
	/// balance is a property of the row. The heat is NOT in the row: it is the products'
	/// formation enthalpies minus the reactants', read when the row is applied (Hess), so A -> B
	/// -> A releases nothing. Immutable.
	/// </summary>
	public sealed class ChemReaction
	{
		private readonly ChemTerm[] reactants;
		private readonly ChemTerm[] products;

		public ChemReaction(string id, ChemTerm[] reactants, ChemTerm[] products)
			: this(id, ChemReactionKind.Direct, reactants, products, 0f)
		{
		}

		/// <summary>
		/// A row of a given <paramref name="kind"/>. An
		/// <see cref="ChemReactionKind.Interface"/> row needs a positive
		/// <paramref name="rateKgPerSecond"/>; the other kinds ignore it.
		/// </summary>
		public ChemReaction(string id, ChemReactionKind kind, ChemTerm[] reactants, ChemTerm[] products,
			float rateKgPerSecond = 0f)
		{
			if (string.IsNullOrEmpty(id))
			{
				throw new ArgumentException("A reaction needs an id.", "id");
			}
			if (reactants == null || products == null)
			{
				throw new ArgumentNullException(reactants == null ? "reactants" : "products");
			}
			Id = id;
			Hash = global::Hash.SDBMLower(id);
			this.reactants = (ChemTerm[])reactants.Clone();
			this.products = (ChemTerm[])products.Clone();
			Kind = kind;
			RateKgPerSecond = kind == ChemReactionKind.Interface ? rateKgPerSecond : 0f;
		}

		/// <summary>What runs the row. <see cref="ChemReactionKind.Direct"/> unless constructed otherwise.</summary>
		public ChemReactionKind Kind { get; }

		/// <summary>An Interface row's kg of extent per second per shared face; 0 for the other kinds.</summary>
		public float RateKgPerSecond { get; }

		/// <summary>This row with another <see cref="RateKgPerSecond"/> (an Interface row built by
		/// <see cref="TryFromMoles(string, ChemReactionKind, ChemMoles[], ChemMoles[], out ChemReaction, out string)"/>).</summary>
		public ChemReaction WithRate(float rateKgPerSecond)
		{
			return new ChemReaction(Id, Kind, reactants, products, rateKgPerSecond);
		}

		/// <summary>The caller's name for it; the SimDLL keys the row by <see cref="Hash"/>.</summary>
		public string Id { get; }

		/// <summary>Klei's <c>Hash.SDBMLower</c> of <see cref="Id"/>, the row's id on the wire.</summary>
		public int Hash { get; }

		public IReadOnlyList<ChemTerm> Reactants
		{
			get { return Array.AsReadOnly(reactants); }
		}

		public IReadOnlyList<ChemTerm> Products
		{
			get { return Array.AsReadOnly(products); }
		}

		internal ChemTerm[] ReactantArray
		{
			get { return reactants; }
		}

		internal ChemTerm[] ProductArray
		{
			get { return products; }
		}

		/// <summary>
		/// A row from a balanced equation in moles (2 NaCl + 2 H2O -> 2 NaOH + Cl2 + H2), converted
		/// with the REAL molecular masses from <see cref="MaterialPropertyRegistry"/> and scaled so
		/// one kilogram of reactants is one kilogram of extent.
		///
		/// TABULATED MASSES DO NOT BALANCE TO 1e-6. Each is rounded on its own (NaCl 58.443, NaOH
		/// 39.997), so a correct equation lands a few parts in 1e5 off, and the SimDLL refuses
		/// anything past <see cref="Chemistry.BalanceTolerance"/>. Within
		/// <see cref="MoleBalanceTolerance"/> the products are scaled to the reactants' total, which
		/// conserves mass exactly and moves each product by at most that fraction; past it the
		/// equation is wrong and this returns false with the gap in <paramref name="error"/>.
		/// </summary>
		public static bool TryFromMoles(string id, ChemMoles[] reactants, ChemMoles[] products,
			out ChemReaction reaction, out string error)
		{
			return TryFromMoles(id, ChemReactionKind.Direct, reactants, products, out reaction, out error);
		}

		/// <summary>
		/// <see cref="TryFromMoles(string, ChemMoles[], ChemMoles[], out ChemReaction, out string)"/>
		/// for a row of a given <paramref name="kind"/>; give an Interface row its rate with
		/// <see cref="WithRate"/>.
		/// </summary>
		public static bool TryFromMoles(string id, ChemReactionKind kind, ChemMoles[] reactants,
			ChemMoles[] products, out ChemReaction reaction, out string error)
		{
			reaction = null;
			error = null;
			if (string.IsNullOrEmpty(id) || reactants == null || products == null
				|| reactants.Length == 0 || products.Length == 0)
			{
				error = "an id and at least one reactant and one product are required";
				return false;
			}
			double[] kgIn = new double[reactants.Length];
			double[] kgOut = new double[products.Length];
			double totalIn = 0.0;
			double totalOut = 0.0;
			for (int pass = 0; pass < 2; pass++)
			{
				ChemMoles[] side = pass == 0 ? reactants : products;
				double[] kg = pass == 0 ? kgIn : kgOut;
				for (int i = 0; i < side.Length; i++)
				{
					if (!(side[i].Moles > 0.0) || double.IsInfinity(side[i].Moles))
					{
						error = side[i].Element + ": moles must be finite and above 0";
						return false;
					}
					if (!MaterialPropertyRegistry.TryGetMolecularMassGPerMol(side[i].Element, out float m)
						|| !(m > 0f))
					{
						error = side[i].Element + " has no real molecular mass in MaterialPropertyRegistry; "
							+ "write this row in kilograms instead";
						return false;
					}
					kg[i] = side[i].Moles * m;
					if (pass == 0)
					{
						totalIn += kg[i];
					}
					else
					{
						totalOut += kg[i];
					}
				}
			}
			double gap = Math.Abs(totalOut - totalIn) / totalIn;
			if (gap > MoleBalanceTolerance)
			{
				error = "the equation does not balance: " + totalIn.ToString("G7") + " g of reactants "
					+ "against " + totalOut.ToString("G7") + " g of products (" + gap.ToString("E2")
					+ " relative, past " + MoleBalanceTolerance.ToString("E0") + ")";
				return false;
			}
			ChemTerm[] r = new ChemTerm[reactants.Length];
			ChemTerm[] p = new ChemTerm[products.Length];
			for (int i = 0; i < r.Length; i++)
			{
				r[i] = new ChemTerm(reactants[i].Element, (float)(kgIn[i] / totalIn));
			}
			for (int i = 0; i < p.Length; i++)
			{
				p[i] = new ChemTerm(products[i].Element, (float)(kgOut[i] / totalOut));
			}
			reaction = new ChemReaction(id, kind, r, p);
			return true;
		}

		/// <summary>How far a mole-written equation may miss balance before it is called wrong.</summary>
		public const double MoleBalanceTolerance = 1e-3;

		public override string ToString()
		{
			return Id + ": " + string.Join(" + ", Array.ConvertAll(reactants, t => t.ToString())) + " -> "
				+ string.Join(" + ", Array.ConvertAll(products, t => t.ToString()));
		}
	}

	/// <summary>
	/// Running totals of every successful <see cref="Chemistry.Apply(string, ChemMass[], int, float, double, ChemMass[], out ChemApplyResult)"/>
	/// since the current world opened.
	/// </summary>
	public struct ChemistryCounters
	{
		/// <summary>Kilograms of reactants consumed.</summary>
		public double ReactedKg;
		/// <summary>-dH summed, J: positive for net exothermic chemistry.</summary>
		public double HeatReleasedJ;
		/// <summary>Energy callers supplied (a cell's electricity), J.</summary>
		public double DrivenEnergyJ;
		/// <summary>Successful applies.</summary>
		public long Applies;

		public override string ToString()
		{
			return Applies + " applies, " + ReactedKg.ToString("G6") + " kg reacted, "
				+ HeatReleasedJ.ToString("G6") + " J released, " + DrivenEnergyJ.ToString("G6") + " J driven";
		}
	}

	/// <summary>
	/// The chemistry facade (chemistry-scope.md §3.6, the M1 subset): species, the reaction
	/// table, and the managed executor that runs a row on masses the caller holds.
	///
	/// The SimDLL has ONE reaction table and this is its only writer. A row is content data: it
	/// is not saved, so <see cref="PushToSimAtEveryOpening"/> re-sends every species and row each
	/// time a world opens, as element attributes are. Registration may be called from
	/// <c>OnLoad</c>, before any sim exists; it is validated at once and sent when a world opens
	/// (or at once, when one already has).
	///
	/// ON A SIMDLL WITHOUT CHEMISTRY (stock, or custom without the chemistry exports) nothing is sent,
	/// registration still validates and returns its answer, and every apply returns false with
	/// <see cref="ChemResult.Unavailable"/> after one warning. Nothing throws.
	///
	/// Game thread only, like every SimDLL export this framework wraps.
	/// </summary>
	public static class Chemistry
	{
		/// <summary><c>ext::kChemMaxTerms</c>: reactants plus products in one row.</summary>
		public const int MaxTerms = 8;

		/// <summary><c>ext::kChemMaxReactions</c>: rows in the SimDLL's table.</summary>
		public const int MaxReactions = 256;

		/// <summary><c>ext::kChemBalanceTolerance</c>: |kg in - kg out| / kg in the SimDLL accepts.</summary>
		public const double BalanceTolerance = 1e-6;

		public const string FormationEnthalpyAttribute = "chem.formation_enthalpy";
		public const string AcidBaseAttribute = "chem.acid_base";

		/// <summary>The SimDLL's element attribute: nonzero on a LIQUID that solutes dissolve in.</summary>
		public const string SolventAttribute = "chem.solvent";

		/// <summary>The SimDLL's cell property: kg of solute per lane, liquid-carried and saved.</summary>
		public const string SoluteMassProperty = "chem.solute_mass";

		/// <summary><c>ext::kSoluteLanes</c>. A save stores lanes by number.</summary>
		public const int SoluteLanes = 8;

		/// <summary>Net acid or base equivalents per kg of solvent under which
		/// <see cref="PhClass"/> reads a solution as neutral (about pH 4 to 10).</summary>
		public const double NeutralEquivalentsPerKg = 1e-4;

		private const int MessageBytes = 80;
		private const int KindTailBytes = 8;
		private const int LaneMessageBytes = 24;

		private struct Lane
		{
			public bool Bound;
			public SimHashes Species;
			public float Solubility293KgPerKg;
			public float SlopePerK;
			public float AqueousFormationEnthalpyJPerKg;
		}

		private static readonly Lane[] lanes = new Lane[SoluteLanes];
		private static readonly HashSet<SimHashes> solvents = new HashSet<SimHashes>();

		/// <summary>
		/// Fired with (lane, species) each time a lane binding reaches the SimDLL: at
		/// <see cref="RegisterSoluteLane"/> with a world open, and for every bound lane at every
		/// world opening (the binding is not saved). A transport layer that carries solutes
		/// (pipes, storage) subscribes here rather than polling.
		/// </summary>
		public static event Action<int, SimHashes> SoluteLaneBound;

		private sealed class Species
		{
			public ChemSpecies Spec;
			public float JPerKg;
		}

		private static readonly Dictionary<SimHashes, Species> species = new Dictionary<SimHashes, Species>();
		private static readonly Dictionary<string, ChemReaction> reactions = new Dictionary<string, ChemReaction>();
		private static readonly Dictionary<int, string> idsByHash = new Dictionary<int, string>();
		private static readonly List<ChemReaction> order = new List<ChemReaction>();
		private static readonly HashSet<long> warnedRefusals = new HashSet<long>();

		private static ChemistryCounters counters;
		private static bool pushAtEveryOpening;

		// ------------------------------------------------------------------ species

		/// <summary>
		/// Registers (or replaces) what the reaction table knows about <paramref name="id"/>, and
		/// writes <c>chem.formation_enthalpy</c> (and <c>chem.acid_base</c>) for it. Returns false
		/// with a warning when the enthalpy cannot be put in J/kg (a pure species with no real
		/// molecular mass) or does not fit a float.
		/// </summary>
		public static bool RegisterSpecies(SimHashes id, ChemSpecies s)
		{
			if (s == null)
			{
				throw new ArgumentNullException("s");
			}
			if (!s.TryResolveJPerKg(id, out double jPerKg, out string why))
			{
				FrameworkLog.Warn("Chemistry.RegisterSpecies(" + id + ") refused: " + why + ".");
				return false;
			}
			if (Math.Abs(jPerKg) > float.MaxValue)
			{
				FrameworkLog.Warn("Chemistry.RegisterSpecies(" + id + ") refused: " + jPerKg.ToString("G6")
					+ " J/kg does not fit the attribute's float.");
				return false;
			}
			bool hadAcidBase = species.TryGetValue(id, out Species old) && old.Spec.HasAcidBase;
			Species entry = new Species { Spec = s, JPerKg = (float)jPerKg };
			species[id] = entry;
			if (SimOpen())
			{
				if (hadAcidBase && !s.HasAcidBase && AcidBaseIndex() >= 0)
				{
					SimExtElementAttributes.Clear(AcidBaseIndex(), id);
				}
				PushSpecies(id, entry);
			}
			return true;
		}

		public static bool TryGetSpecies(SimHashes id, out ChemSpecies s)
		{
			if (species.TryGetValue(id, out Species entry))
			{
				s = entry.Spec;
				return true;
			}
			s = null;
			return false;
		}

		/// <summary>The J/kg this facade sends for <paramref name="id"/>, after the J/mol conversion.</summary>
		public static bool TryGetFormationEnthalpyJPerKg(SimHashes id, out float jPerKg)
		{
			if (species.TryGetValue(id, out Species entry))
			{
				jPerKg = entry.JPerKg;
				return true;
			}
			jPerKg = 0f;
			return false;
		}

		// ------------------------------------------------------------------ solutions

		/// <summary>
		/// Binds lane <paramref name="lane"/> of <c>chem.solute_mass</c> to
		/// <paramref name="species"/> (an element, or a species-only hash no element carries).
		/// <paramref name="solubility293KgPerKg"/> is kg of solute per kg of solvent at 293.15 K,
		/// moving by <paramref name="slopePerK"/> per kelvin and clamped at 0; above it the excess
		/// leaves as the species' SOLID element as debris in the cell, if the species is one
		/// (+Infinity never precipitates). <paramref name="aqueousFormationEnthalpyJPerKg"/> prices
		/// every reaction term bound to the lane, so the heat of solution books when a precipitate
		/// leaves it. Register lanes before the rows that use them. Returns false with a warning
		/// on a bad lane or number, a species already on another lane, or the SimDLL's refusal.
		/// </summary>
		public static bool RegisterSoluteLane(int lane, SimHashes species, float solubility293KgPerKg,
			float slopePerK, float aqueousFormationEnthalpyJPerKg)
		{
			string problem = null;
			if (lane < 0 || lane >= SoluteLanes)
			{
				problem = "lane " + lane + " is outside 0.." + (SoluteLanes - 1);
			}
			else if (!(solubility293KgPerKg >= 0f) || float.IsNaN(slopePerK) || float.IsInfinity(slopePerK)
				|| float.IsNaN(aqueousFormationEnthalpyJPerKg)
				|| float.IsInfinity(aqueousFormationEnthalpyJPerKg)
				|| (float.IsPositiveInfinity(solubility293KgPerKg) && slopePerK != 0f))
			{
				problem = "the solubility must be >= 0 (or +Infinity with no slope) and the slope and "
					+ "enthalpy finite";
			}
			else
			{
				for (int i = 0; i < SoluteLanes; i++)
				{
					if (i != lane && lanes[i].Bound && lanes[i].Species == species)
					{
						problem = species + " already holds lane " + i;
						break;
					}
				}
			}
			if (problem != null)
			{
				FrameworkLog.Warn("Chemistry.RegisterSoluteLane(" + lane + ", " + species + ") refused: "
					+ problem + ".");
				return false;
			}
			Lane entry = new Lane
			{
				Bound = true,
				Species = species,
				Solubility293KgPerKg = solubility293KgPerKg,
				SlopePerK = slopePerK,
				AqueousFormationEnthalpyJPerKg = aqueousFormationEnthalpyJPerKg,
			};
			if (SimOpen() && SolutionsInSim())
			{
				ChemResult sent = SendLane(lane, entry, false);
				if (sent != ChemResult.Ok)
				{
					FrameworkLog.Warn("Chemistry.RegisterSoluteLane(" + lane + ", " + species
						+ ") refused by the SimDLL: " + sent + ".");
					return false;
				}
				lanes[lane] = entry;
				RaiseLaneBound(lane, species);
				return true;
			}
			lanes[lane] = entry;
			return true;
		}

		/// <summary>Unbinds a lane. Its solute stays in the cells, inert, until a binding returns.</summary>
		public static bool RemoveSoluteLane(int lane)
		{
			if (lane < 0 || lane >= SoluteLanes || !lanes[lane].Bound)
			{
				return false;
			}
			if (SimOpen() && SolutionsInSim())
			{
				SendLane(lane, lanes[lane], true);
			}
			lanes[lane] = default(Lane);
			return true;
		}

		/// <summary>The species bound to <paramref name="lane"/>; false when the lane is unbound.</summary>
		public static bool TryGetSoluteLane(int lane, out SimHashes species)
		{
			if (lane >= 0 && lane < SoluteLanes && lanes[lane].Bound)
			{
				species = lanes[lane].Species;
				return true;
			}
			species = default(SimHashes);
			return false;
		}

		/// <summary>The lane <paramref name="species"/> is bound to, or -1.</summary>
		public static int SoluteLaneOf(SimHashes species)
		{
			for (int i = 0; i < SoluteLanes; i++)
			{
				if (lanes[i].Bound && lanes[i].Species == species)
				{
					return i;
				}
			}
			return -1;
		}

		/// <summary>
		/// Marks a LIQUID element as a solvent (writes <c>chem.solvent</c>), or unmarks it. A solute
		/// added to a cell whose element is not a solvent is refused and handed back on
		/// <see cref="LiquidPayload.Released"/> as <see cref="LiquidPayloadReleaseReason.ReleasedNoSolvent"/>.
		/// Re-sent at every world opening.
		/// </summary>
		public static void SetSolvent(SimHashes element, bool on = true)
		{
			if (on)
			{
				solvents.Add(element);
			}
			else
			{
				solvents.Remove(element);
			}
			if (SimOpen())
			{
				PushSolvent(element, on);
			}
		}

		public static bool IsSolvent(SimHashes element)
		{
			return solvents.Contains(element);
		}

		/// <summary>The kg of solute in <paramref name="lane"/> of game cell <paramref name="cell"/>;
		/// false on a SimDLL without solutions or an invalid cell or lane.</summary>
		public static bool TryGetSoluteKg(int cell, int lane, out float kg)
		{
			kg = 0f;
			int prop = SoluteMassIndex();
			if (prop < 0 || lane < 0 || lane >= SoluteLanes)
			{
				return false;
			}
			return SimExtCellProperties.TryReadFloat(prop, cell, out kg, lane);
		}

		/// <summary>
		/// Adds <paramref name="kg"/> (negative removes) to <paramref name="lane"/> of
		/// <paramref name="cell"/>. The solute carries no heat: a caller dissolving matter that had
		/// a temperature pays its m*c*T into the cell itself (GasMixtureFacade.ModifyCellEnergy), so
		/// nothing is created or lost. Silent on a SimDLL without solutions.
		/// </summary>
		public static void AddSoluteKg(int cell, int lane, float kg)
		{
			int prop = SoluteMassIndex();
			if (prop < 0 || lane < 0 || lane >= SoluteLanes)
			{
				return;
			}
			SimExtCellProperties.AddFloat(prop, cell, kg, lane);
		}

		/// <summary>
		/// The acid-base class of game cell <paramref name="cell"/>, derived on read: the
		/// net equivalents of every bound lane's species (<see cref="ChemSpecies.WithAcidBase"/>)
		/// per kg of the cell's solvent, against <see cref="NeutralEquivalentsPerKg"/>. A species
		/// with no acid-base entry counts as neutral. Nothing is saved.
		/// </summary>
		public static ChemPhClass PhClass(int cell)
		{
			if (!Grid.IsValidCell(cell) || SoluteMassIndex() < 0)
			{
				return ChemPhClass.None;
			}
			Element e = Grid.Element[cell];
			if (e == null || !e.IsLiquid || !solvents.Contains(e.id) || !(Grid.Mass[cell] > 0f))
			{
				return ChemPhClass.None;
			}
			double equivalents = 0.0;
			for (int lane = 0; lane < SoluteLanes; lane++)
			{
				if (!lanes[lane].Bound || !species.TryGetValue(lanes[lane].Species, out Species s)
					|| !s.Spec.HasAcidBase || !TryGetSoluteKg(cell, lane, out float kg) || !(kg > 0f))
				{
					continue;
				}
				equivalents += kg * (double)s.Spec.AcidBaseEquivalentsPerKg;
			}
			double perKg = equivalents / Grid.Mass[cell];
			if (perKg > NeutralEquivalentsPerKg)
			{
				return ChemPhClass.Acidic;
			}
			return perKg < -NeutralEquivalentsPerKg ? ChemPhClass.Basic : ChemPhClass.Neutral;
		}

		// ------------------------------------------------------------------ reactions

		/// <summary>
		/// Registers (or replaces, by id) a reaction row. Returns false with a warning when the row
		/// would be refused: no reactant or no product, more than <see cref="MaxTerms"/> terms, a
		/// kg not above 0, a species twice on one side, a species not registered through
		/// <see cref="RegisterSpecies"/>, a mass imbalance past <see cref="BalanceTolerance"/>, a
		/// full table, an id whose hash another id already holds, or -- when a world is open -- the
		/// SimDLL's own refusal.
		/// </summary>
		public static bool RegisterReaction(ChemReaction r)
		{
			if (r == null)
			{
				throw new ArgumentNullException("r");
			}
			string problem = Validate(r);
			if (problem == null && idsByHash.TryGetValue(r.Hash, out string holder) && holder != r.Id)
			{
				problem = "its hash 0x" + r.Hash.ToString("X8") + " is already reaction \"" + holder + "\"'s";
			}
			if (problem == null && !reactions.ContainsKey(r.Id) && reactions.Count >= MaxReactions)
			{
				problem = "the table already holds " + MaxReactions + " rows";
			}
			if (problem != null)
			{
				FrameworkLog.Warn("Chemistry.RegisterReaction(\"" + r.Id + "\") refused: " + problem + ".");
				return false;
			}
			if (problem == null && r.Kind != ChemReactionKind.Direct && SimOpen() && !SolutionsInSim())
			{
				problem = "a " + r.Kind + " row needs a SimDLL with cell chemistry (this SimDLL has none)";
			}
			if (problem != null)
			{
				FrameworkLog.Warn("Chemistry.RegisterReaction(\"" + r.Id + "\") refused: " + problem + ".");
				return false;
			}
			if (SimOpen() && ChemistryInSim())
			{
				ChemResult sent = SendReaction(r, false);
				if (sent != ChemResult.Ok)
				{
					FrameworkLog.Warn("Chemistry.RegisterReaction(\"" + r.Id + "\") refused by the SimDLL: "
						+ sent + ".");
					return false;
				}
			}
			if (reactions.TryGetValue(r.Id, out ChemReaction previous))
			{
				order[order.IndexOf(previous)] = r;
			}
			else
			{
				order.Add(r);
			}
			reactions[r.Id] = r;
			idsByHash[r.Hash] = r.Id;
			return true;
		}

		/// <summary>Removes a row by id. Returns false when no row has that id.</summary>
		public static bool RemoveReaction(string id)
		{
			if (id == null || !reactions.TryGetValue(id, out ChemReaction r))
			{
				return false;
			}
			if (SimOpen() && ChemistryInSim())
			{
				SendReaction(r, true);
			}
			reactions.Remove(id);
			idsByHash.Remove(r.Hash);
			order.Remove(r);
			return true;
		}

		public static bool TryGetReaction(string id, out ChemReaction r)
		{
			if (id != null)
			{
				return reactions.TryGetValue(id, out r);
			}
			r = null;
			return false;
		}

		/// <summary>Every registered row, in registration order.</summary>
		public static IReadOnlyList<ChemReaction> Reactions
		{
			get { return order.AsReadOnly(); }
		}

		private static string Validate(ChemReaction r)
		{
			ChemTerm[] rs = r.ReactantArray;
			ChemTerm[] ps = r.ProductArray;
			if (rs.Length < 1 || ps.Length < 1)
			{
				return "a row needs at least one reactant and one product";
			}
			if (rs.Length + ps.Length > MaxTerms)
			{
				return (rs.Length + ps.Length) + " terms, past the " + MaxTerms + " a row holds";
			}
			double kgIn = 0.0;
			double kgOut = 0.0;
			for (int pass = 0; pass < 2; pass++)
			{
				ChemTerm[] side = pass == 0 ? rs : ps;
				for (int i = 0; i < side.Length; i++)
				{
					float kg = side[i].KgPerExtent;
					if (!(kg > 0f) || float.IsInfinity(kg))
					{
						return side[i].Element + " has " + kg + " kg per extent";
					}
					for (int j = 0; j < i; j++)
					{
						if (side[j].Element == side[i].Element)
						{
							return side[i].Element + " appears twice on one side";
						}
					}
					if (!species.ContainsKey(side[i].Element) && SoluteLaneOf(side[i].Element) < 0)
					{
						return side[i].Element + " is neither a registered species (Chemistry.RegisterSpecies) "
							+ "nor bound to a solute lane (Chemistry.RegisterSoluteLane)";
					}
					if (pass == 0)
					{
						kgIn += kg;
					}
					else
					{
						kgOut += kg;
					}
				}
			}
			if (r.Kind == ChemReactionKind.Interface
				&& (!(r.RateKgPerSecond > 0f) || float.IsInfinity(r.RateKgPerSecond)))
			{
				return "an Interface row needs a positive, finite RateKgPerSecond";
			}
			if (Math.Abs(kgIn - kgOut) > BalanceTolerance * kgIn)
			{
				return "it does not balance: " + kgIn.ToString("G9") + " kg in, " + kgOut.ToString("G9")
					+ " kg out (ChemReaction.TryFromMoles closes the rounding of tabulated masses)";
			}
			return null;
		}

		// ------------------------------------------------------------------ executor

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_ChemApply(int reactionId, ChemMass* inputs, int inputCount,
			float extentKg, double drivenJ, ChemMass* output, int capacity, ChemApplyResult* summary);

		private static bool unavailable;
		private static bool warned;

		/// <summary>
		/// Whether applies can run: false on a SimDLL without chemistry, answered from its message
		/// table (legal before a world exists) or from an apply that already failed.
		/// </summary>
		public static bool Available
		{
			get { return !unavailable && ChemistryInSim(); }
		}

		/// <summary>The totals since the current world opened (reset at every opening).</summary>
		public static ChemistryCounters Counters
		{
			get { return counters; }
		}

		public static void ResetCounters()
		{
			counters = default(ChemistryCounters);
		}

		/// <summary>
		/// Runs <paramref name="extentKg"/> of reaction <paramref name="reactionId"/> on masses the
		/// caller holds (a building's <c>Storage</c>), through <c>SIM_ChemApply</c>. It touches no
		/// world state: the caller removes the consumed reactants and places the products.
		///
		/// <paramref name="inputs"/>[0 .. <paramref name="inputCount"/>) must name every reactant
		/// with at least kgPerExtent * extentKg of it (extra entries are ignored).
		/// <paramref name="drivenJ"/> is the work put in (0 for a spontaneous reaction). On true,
		/// <paramref name="output"/> holds the reactants consumed, then the products made, all
		/// products at one temperature: the consumed reactants' m*cp*T plus drivenJ - dH, over the
		/// products' m*cp. Nothing is floored, so energy closes; a result at or below 0 K is
		/// refused (<see cref="ChemResult.EnergyDeficit"/>). Each distinct refusal is logged once.
		/// </summary>
		public static unsafe bool Apply(string reactionId, ChemMass[] inputs, int inputCount,
			float extentKg, double drivenJ, ChemMass[] output, out ChemApplyResult result)
		{
			result = default(ChemApplyResult);
			if (unavailable)
			{
				result.Status = ChemResult.Unavailable;
				return false;
			}
			if (reactionId == null || !reactions.TryGetValue(reactionId, out ChemReaction r))
			{
				result.Status = ChemResult.UnknownReaction;
				WarnOnce(reactionId == null ? 0 : global::Hash.SDBMLower(reactionId), result.Status,
					"\"" + reactionId + "\" is not a registered reaction");
				return false;
			}
			if (inputs == null || output == null || inputCount < 0 || inputCount > inputs.Length)
			{
				result.Status = ChemResult.BadPayload;
				return false;
			}
			ChemApplyResult summary = default(ChemApplyResult);
			int status;
			try
			{
				fixed (ChemMass* i = inputs)
				fixed (ChemMass* o = output)
				{
					status = SIM_ChemApply(r.Hash, i, inputCount, extentKg, drivenJ, o, output.Length, &summary);
				}
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable();
				result.Status = ChemResult.Unavailable;
				return false;
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				result.Status = ChemResult.Unavailable;
				return false;
			}
			result = summary;
			result.Status = (ChemResult)status;
			if (status != (int)ChemResult.Ok)
			{
				WarnOnce(r.Hash, result.Status, "reaction \"" + r.Id + "\" refused: " + result.Status
					+ " (extent " + extentKg.ToString("G6") + " kg, driven " + drivenJ.ToString("G6") + " J)");
				return false;
			}
			double reacted = 0.0;
			for (int k = 0; k < summary.ReactantCount; k++)
			{
				reacted += output[k].Kg;
			}
			counters.ReactedKg += reacted;
			counters.HeatReleasedJ -= summary.EnthalpyJ;
			counters.DrivenEnergyJ += summary.DrivenJ;
			counters.Applies++;
			return true;
		}

		/// <summary><see cref="Apply(string, ChemMass[], int, float, double, ChemMass[], out ChemApplyResult)"/> over all of <paramref name="inputs"/>.</summary>
		public static bool Apply(string reactionId, ChemMass[] inputs, float extentKg, double drivenJ,
			ChemMass[] output, out ChemApplyResult result)
		{
			return Apply(reactionId, inputs, inputs == null ? 0 : inputs.Length, extentKg, drivenJ, output,
				out result);
		}

		private static void WarnOnce(int hash, ChemResult status, string text)
		{
			long key = ((long)hash << 32) | (uint)(int)status;
			if (warnedRefusals.Add(key))
			{
				FrameworkLog.Warn("Chemistry.Apply: " + text + ". Logged once per reaction and result.");
			}
		}

		private static void MarkUnavailable()
		{
			unavailable = true;
			if (!warned)
			{
				warned = true;
				FrameworkLog.Warn("SimDLL does not export SIM_ChemApply -- reactions are not available "
					+ "from this DLL (stock SimDLL, or a custom build without the chemistry exports). Every apply "
					+ "returns false from here on; nothing will throw.");
			}
		}

		private static void ReportMissingLibrary(DllNotFoundException e)
		{
			// Not latched, for the reason SimRaycast gives: a DLL that could not be found may be
			// found later, while a missing export in a mapped DLL is permanent.
			if (!warned)
			{
				warned = true;
				FrameworkLog.Warn("SimDLL could not be loaded for a chemistry apply: " + e.Message
					+ ". Not latching -- a later call may still succeed.");
			}
		}

		// ------------------------------------------------------------------ pushing

		/// <summary>
		/// Re-sends every species and reaction each time a world opens (and resets
		/// <see cref="Counters"/> then), because none of it is saved. Call once from a mod's
		/// <c>OnLoad</c>; a second call is a no-op.
		/// </summary>
		public static void PushToSimAtEveryOpening(HarmonyLib.Harmony harmony)
		{
			SimExtRegistrar.Install(harmony);
			if (pushAtEveryOpening)
			{
				return;
			}
			pushAtEveryOpening = true;
			SimExtRegistrar.Opening += PushAll;
		}

		/// <summary>Sends every registered species and reaction now. Silent on a SimDLL without chemistry.</summary>
		public static void PushAll()
		{
			counters = default(ChemistryCounters);
			foreach (KeyValuePair<SimHashes, Species> entry in species)
			{
				PushSpecies(entry.Key, entry.Value);
			}
			foreach (SimHashes solvent in solvents)
			{
				PushSolvent(solvent, true);
			}
			if (SolutionsInSim())
			{
				for (int lane = 0; lane < SoluteLanes; lane++)
				{
					if (!lanes[lane].Bound)
					{
						continue;
					}
					ChemResult sent = SendLane(lane, lanes[lane], false);
					if (sent != ChemResult.Ok)
					{
						FrameworkLog.Warn("Chemistry: solute lane " + lane + " (" + lanes[lane].Species
							+ ") was refused by the SimDLL at world open: " + sent + ".");
						continue;
					}
					RaiseLaneBound(lane, lanes[lane].Species);
				}
			}
			if (!ChemistryInSim())
			{
				return;
			}
			foreach (ChemReaction r in order)
			{
				ChemResult sent = SendReaction(r, false);
				if (sent != ChemResult.Ok)
				{
					FrameworkLog.Warn("Chemistry: reaction \"" + r.Id + "\" was refused by the SimDLL at "
						+ "world open: " + sent + ". Applies of it will fail.");
				}
			}
		}

		private static void PushSpecies(SimHashes id, Species entry)
		{
			int enthalpy = FormationEnthalpyIndex();
			if (enthalpy < 0)
			{
				return;
			}
			SimExtElementAttributes.SetFloat(enthalpy, id, entry.JPerKg, 0);
			int acidBase = AcidBaseIndex();
			if (acidBase >= 0 && entry.Spec.HasAcidBase)
			{
				SimExtElementAttributes.SetFloat(acidBase, id, entry.Spec.AcidBaseEquivalentsPerKg, 0);
				SimExtElementAttributes.SetFloat(acidBase, id, entry.Spec.StrongAcidBase ? 1f : 0f, 1);
			}
		}

		private static unsafe ChemResult SendReaction(ChemReaction r, bool clear)
		{
			ChemTerm[] rs = r.ReactantArray;
			ChemTerm[] ps = r.ProductArray;
			// The 0.67 kind tail rides only on a non-Direct row, so a Direct row is M1's 80 bytes.
			int bytes = r.Kind == ChemReactionKind.Direct ? MessageBytes : MessageBytes + KindTailBytes;
			byte* msg = stackalloc byte[MessageBytes + KindTailBytes];
			for (int i = 0; i < MessageBytes + KindTailBytes; i++)
			{
				msg[i] = 0;
			}
			*(int*)msg = r.Hash;
			*(int*)(msg + 4) = clear ? 1 : 0;
			*(int*)(msg + 8) = rs.Length;
			*(int*)(msg + 12) = ps.Length;
			int at = 16;
			for (int pass = 0; pass < 2; pass++)
			{
				ChemTerm[] side = pass == 0 ? rs : ps;
				for (int i = 0; i < side.Length; i++, at += 8)
				{
					*(int*)(msg + at) = (int)side[i].Element;
					*(float*)(msg + at + 4) = side[i].KgPerExtent;
				}
			}
			*(int*)(msg + MessageBytes) = (int)r.Kind;
			*(float*)(msg + MessageBytes + 4) = r.RateKgPerSecond;
			IntPtr reply = global::Sim.SIM_HandleMessage(OniExtMessages.SetChemReaction, bytes, msg);
			if (reply == IntPtr.Zero)
			{
				return ChemResult.Unavailable;
			}
			return (ChemResult)Marshal.ReadInt32(reply);
		}

		private static unsafe ChemResult SendLane(int lane, Lane entry, bool clear)
		{
			byte* msg = stackalloc byte[LaneMessageBytes];
			*(int*)msg = lane;
			*(int*)(msg + 4) = (int)entry.Species;
			*(int*)(msg + 8) = clear ? 1 : 0;
			*(float*)(msg + 12) = entry.Solubility293KgPerKg;
			*(float*)(msg + 16) = entry.SlopePerK;
			*(float*)(msg + 20) = entry.AqueousFormationEnthalpyJPerKg;
			IntPtr reply = global::Sim.SIM_HandleMessage(OniExtMessages.SetSoluteLane, LaneMessageBytes, msg);
			if (reply == IntPtr.Zero)
			{
				return ChemResult.Unavailable;
			}
			return (ChemResult)Marshal.ReadInt32(reply);
		}

		private static void PushSolvent(SimHashes element, bool on)
		{
			int attr = SolventIndex();
			if (attr < 0)
			{
				return;
			}
			if (on)
			{
				SimExtElementAttributes.SetFloat(attr, element, 1f, 0);
			}
			else
			{
				SimExtElementAttributes.Clear(attr, element);
			}
		}

		private static void RaiseLaneBound(int lane, SimHashes species)
		{
			Action<int, SimHashes> handler = SoluteLaneBound;
			if (handler == null)
			{
				return;
			}
			try
			{
				handler(lane, species);
			}
			catch (Exception e)
			{
				FrameworkLog.Warn("Chemistry.SoluteLaneBound handler threw for lane " + lane + ": " + e);
			}
		}

		// Asked of the DLL's message table, as ChemistryInSim: a SimDLL with cell chemistry knows kSetSoluteLane.
		private static bool SolutionsInSim()
		{
			return SimExtMessages.TryGetById(OniExtMessages.SetSoluteLane, out SimExtMessages.Descriptor _);
		}

		// A world is open once the registrar has seen an allocation; before that the SimDLL has no
		// instance to receive anything, and the first Opening sends it all.
		private static bool SimOpen()
		{
			return SimExtRegistrar.Generation > 0;
		}

		// Asked of the DLL's own message table, never by sending: a stock SimDLL is not to be handed
		// an id it does not know.
		private static bool ChemistryInSim()
		{
			return SimExtMessages.TryGetById(OniExtMessages.SetChemReaction, out SimExtMessages.Descriptor _);
		}

		private static long indexGeneration = -1;
		private static int formationEnthalpyIndex = -1;
		private static int acidBaseIndex = -1;
		private static int solventIndex = -1;
		private static int soluteMassIndex = -1;

		private static void RefreshIndices()
		{
			if (indexGeneration == SimExtRegistrar.Generation)
			{
				return;
			}
			indexGeneration = SimExtRegistrar.Generation;
			formationEnthalpyIndex = SimExtElementAttributes.Find(FormationEnthalpyAttribute);
			acidBaseIndex = SimExtElementAttributes.Find(AcidBaseAttribute);
			solventIndex = SimExtElementAttributes.Find(SolventAttribute);
			soluteMassIndex = SimExtCellProperties.Find(SoluteMassProperty);
		}

		private static int SolventIndex()
		{
			RefreshIndices();
			return solventIndex;
		}

		private static int SoluteMassIndex()
		{
			RefreshIndices();
			return soluteMassIndex;
		}

		private static int FormationEnthalpyIndex()
		{
			RefreshIndices();
			return formationEnthalpyIndex;
		}

		private static int AcidBaseIndex()
		{
			RefreshIndices();
			return acidBaseIndex;
		}
	}
}
