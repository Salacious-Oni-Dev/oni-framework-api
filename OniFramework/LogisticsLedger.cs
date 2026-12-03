using System;
using System.Collections.Generic;

namespace OniFramework.Logistics
{
	/// <summary>
	/// What a cargo line is OF: an element (by its tag) or a discrete prefab. Two keys are equal
	/// when their tags are equal; <see cref="IsElement"/> is derived, never compared.
	/// </summary>
	public readonly struct CargoKey : IEquatable<CargoKey>
	{
		public Tag Id { get; }

		// 1 element, 2 prefab, 0 not yet known: a key made by Of(Tag) before ElementLoader has filled
		// elementTagTable (at a mod's OnLoad, where ElementLoader.GetElement throws) asks again on read.
		private readonly byte kind;

		/// <summary>True when <see cref="Id"/> names an element (SimHashes.X.CreateTag()).</summary>
		public bool IsElement
		{
			get { return kind == 1 || (kind == 0 && ElementLoader.elementTagTable != null && ElementLoader.GetElement(Id) != null); }
		}

		public CargoKey(Tag id, bool isElement)
		{
			Id = id;
			kind = isElement ? (byte)1 : (byte)2;
		}

		private CargoKey(Tag id)
		{
			Id = id;
			kind = 0;
		}

		public static CargoKey Of(SimHashes element)
		{
			return new CargoKey(element.CreateTag(), true);
		}

		/// <summary>A prefab tag, or an element's tag. An element tag is recognised and keyed as one. Safe at a
		/// mod's OnLoad: before the elements load, the key decides when <see cref="IsElement"/> is first read.</summary>
		public static CargoKey Of(Tag prefabTag)
		{
			if (ElementLoader.elementTagTable == null)
			{
				return new CargoKey(prefabTag);
			}
			return new CargoKey(prefabTag, ElementLoader.GetElement(prefabTag) != null);
		}

		/// <summary>The element this key names, or null for a prefab key.</summary>
		public Element Element
		{
			get { return IsElement ? ElementLoader.GetElement(Id) : null; }
		}

		public bool Equals(CargoKey other)
		{
			return Id == other.Id;
		}

		public override bool Equals(object obj)
		{
			return obj is CargoKey other && Equals(other);
		}

		public override int GetHashCode()
		{
			return Id.GetHash();
		}

		public static bool operator ==(CargoKey a, CargoKey b)
		{
			return a.Equals(b);
		}

		public static bool operator !=(CargoKey a, CargoKey b)
		{
			return !a.Equals(b);
		}

		public override string ToString()
		{
			return Id.Name;
		}
	}

	/// <summary>
	/// A quantity of one key with its enthalpy and germs (R12: matter is moved, never created, so
	/// a line carries its temperature and disease everywhere it goes). <see cref="Kg"/> is units
	/// for a discrete prefab.
	/// </summary>
	public readonly struct CargoLine
	{
		public CargoKey Key { get; }
		public float Kg { get; }
		public float TemperatureK { get; }

		/// <summary><c>byte.MaxValue</c> is no disease, as in ONI.</summary>
		public byte DiseaseIdx { get; }
		public int DiseaseCount { get; }

		public CargoLine(CargoKey key, float kg, float temperatureK, byte diseaseIdx, int diseaseCount)
		{
			Key = key;
			Kg = kg;
			TemperatureK = temperatureK;
			if (diseaseIdx == byte.MaxValue || diseaseCount <= 0)
			{
				DiseaseIdx = byte.MaxValue;
				DiseaseCount = 0;
			}
			else
			{
				DiseaseIdx = diseaseIdx;
				DiseaseCount = diseaseCount;
			}
		}

		public static CargoLine Of(PrimaryElement pe)
		{
			if (pe == null)
			{
				throw new ArgumentNullException("pe");
			}
			// Every ore, liquid and gas chunk a storage holds carries ElementChunk; a discrete
			// prefab (a seed, a meal) does not, and is keyed by its prefab tag in units.
			bool isElement = pe.GetComponent<ElementChunk>() != null;
			CargoKey key = isElement ? CargoKey.Of(pe.ElementID) : CargoKey.Of(pe.GetComponent<KPrefabID>().PrefabTag);
			return new CargoLine(key, isElement ? pe.Mass : pe.Units, pe.Temperature, pe.DiseaseIdx, pe.DiseaseCount);
		}

		/// <summary>
		/// Two lines of the same key mixed the way a storage mixes them: temperature by
		/// <c>Klei.SimUtil.CalculateFinalTemperature</c>, germs by
		/// <c>Klei.SimUtil.CalculateFinalDiseaseInfo</c>.
		/// </summary>
		public static CargoLine Merge(CargoLine a, CargoLine b)
		{
			if (a.Key != b.Key)
			{
				throw new ArgumentException("CargoLine.Merge: keys differ (" + a.Key + ", " + b.Key + ")");
			}
			if (a.Kg <= 0f)
			{
				return new CargoLine(a.Key, a.Kg + b.Kg, b.TemperatureK, b.DiseaseIdx, b.DiseaseCount);
			}
			if (b.Kg <= 0f)
			{
				return new CargoLine(a.Key, a.Kg + b.Kg, a.TemperatureK, a.DiseaseIdx, a.DiseaseCount);
			}
			float t = Klei.SimUtil.CalculateFinalTemperature(a.Kg, a.TemperatureK, b.Kg, b.TemperatureK);
			Klei.SimUtil.DiseaseInfo d = Klei.SimUtil.CalculateFinalDiseaseInfo(a.DiseaseIdx, a.DiseaseCount,
				b.DiseaseIdx, b.DiseaseCount);
			return new CargoLine(a.Key, a.Kg + b.Kg, t, d.idx, d.count);
		}

		/// <summary>A slice of <paramref name="kg"/> at this line's temperature, germs pro rata.</summary>
		public CargoLine Slice(float kg)
		{
			int count = Kg > 0f ? (int)((double)DiseaseCount * kg / Kg) : 0;
			return new CargoLine(Key, kg, TemperatureK, DiseaseIdx, count);
		}

		public override string ToString()
		{
			return Key + " " + Kg.ToString("0.###") + " kg @ " + TemperatureK.ToString("0.##") + " K";
		}
	}

	/// <summary>Per-key and total mass counters of one ledger, for conservation checks [D3 A].</summary>
	public sealed class LedgerCounters
	{
		internal readonly Dictionary<CargoKey, float> credited = new Dictionary<CargoKey, float>();
		internal readonly Dictionary<CargoKey, float> debited = new Dictionary<CargoKey, float>();
		internal readonly Dictionary<CargoKey, float> produced = new Dictionary<CargoKey, float>();

		public float CreditedKg(CargoKey key) { return Read(credited, key); }
		public float DebitedKg(CargoKey key) { return Read(debited, key); }
		public float ProducedKg(CargoKey key) { return Read(produced, key); }
		public float CreditedKgTotal { get { return Sum(credited); } }
		public float DebitedKgTotal { get { return Sum(debited); } }
		public float ProducedKgTotal { get { return Sum(produced); } }

		internal static void Add(Dictionary<CargoKey, float> d, CargoKey key, float kg)
		{
			d.TryGetValue(key, out float v);
			d[key] = v + kg;
		}

		private static float Read(Dictionary<CargoKey, float> d, CargoKey key)
		{
			return d.TryGetValue(key, out float v) ? v : 0f;
		}

		private static float Sum(Dictionary<CargoKey, float> d)
		{
			float s = 0f;
			foreach (float v in d.Values)
			{
				s += v;
			}
			return s;
		}
	}

	/// <summary>
	/// A counted stock of cargo lines, one line per key. It is never a source except through
	/// declared production, which <see cref="Produce"/> credits and <see cref="LedgerCounters.ProducedKg"/>
	/// shows [D3 A]. Sim-thread only.
	/// </summary>
	public sealed class LedgerInventory
	{
		private readonly List<CargoLine> lines = new List<CargoLine>();

		public IReadOnlyList<CargoLine> Lines { get { return lines; } }
		public LedgerCounters Counters { get; } = new LedgerCounters();

		public float Available(CargoKey key)
		{
			int i = IndexOf(key);
			return i < 0 ? 0f : lines[i].Kg;
		}

		public bool CanDebit(CargoKey key, float kg)
		{
			return kg >= 0f && Available(key) >= kg;
		}

		/// <summary>Removes <paramref name="kg"/> and returns the slice: same K, germs pro rata.</summary>
		public CargoLine Debit(CargoKey key, float kg)
		{
			int i = IndexOf(key);
			if (i < 0 || kg < 0f || lines[i].Kg < kg)
			{
				throw new InvalidOperationException("LedgerInventory.Debit: " + kg + " kg of " + key
					+ " requested, " + Available(key) + " available");
			}
			CargoLine line = lines[i];
			CargoLine slice = line.Slice(kg);
			CargoLine rest = new CargoLine(key, line.Kg - kg, line.TemperatureK, line.DiseaseIdx,
				line.DiseaseCount - slice.DiseaseCount);
			if (rest.Kg <= 0f)
			{
				lines.RemoveAt(i);
			}
			else
			{
				lines[i] = rest;
			}
			LedgerCounters.Add(Counters.debited, key, kg);
			return slice;
		}

		/// <summary>Adds a line, merged into any existing line of its key.</summary>
		public void Credit(CargoLine line)
		{
			Put(line);
			LedgerCounters.Add(Counters.credited, line.Key, line.Kg);
		}

		/// <summary>Declared production: credited and counted as produced, not as received.</summary>
		public void Produce(CargoLine line)
		{
			Put(line);
			LedgerCounters.Add(Counters.produced, line.Key, line.Kg);
		}

		/// <summary>Restores a saved line without touching the counters (blob load only).</summary>
		internal void Restore(CargoLine line)
		{
			Put(line);
		}

		private void Put(CargoLine line)
		{
			if (line.Kg <= 0f)
			{
				return;
			}
			int i = IndexOf(line.Key);
			if (i < 0)
			{
				lines.Add(line);
			}
			else
			{
				lines[i] = CargoLine.Merge(lines[i], line);
			}
		}

		private int IndexOf(CargoKey key)
		{
			for (int i = 0; i < lines.Count; i++)
			{
				if (lines[i].Key == key)
				{
					return i;
				}
			}
			return -1;
		}
	}

	/// <summary>One fixed-ratio barter row (R6: there is no currency).</summary>
	public sealed class BarterRow
	{
		/// <summary>What leaves the rocket into the partner.</summary>
		public CargoKey PartnerReceives { get; }

		/// <summary>What leaves the partner into the rocket.</summary>
		public CargoKey PartnerGives { get; }

		/// <summary>kg given per kg received. Fixed.</summary>
		public float Ratio { get; }

		/// <summary>Per exchange, on <see cref="PartnerReceives"/>. A quote under it is rejected.</summary>
		public float MinLotKg { get; }
		public float MaxLotKg { get; }

		public BarterRow(CargoKey partnerReceives, CargoKey partnerGives, float ratio, float minLotKg,
			float maxLotKg)
		{
			if (!(ratio > 0f) || float.IsInfinity(ratio))
			{
				throw new ArgumentOutOfRangeException("ratio", "BarterRow ratio must be finite and > 0");
			}
			if (minLotKg < 0f || maxLotKg < minLotKg)
			{
				throw new ArgumentOutOfRangeException("minLotKg", "BarterRow needs 0 <= minLotKg <= maxLotKg");
			}
			PartnerReceives = partnerReceives;
			PartnerGives = partnerGives;
			Ratio = ratio;
			MinLotKg = minLotKg;
			MaxLotKg = maxLotKg;
		}
	}

	public sealed class BarterTable
	{
		private readonly List<BarterRow> rows;

		public IReadOnlyList<BarterRow> Rows { get { return rows; } }

		public BarterTable(IEnumerable<BarterRow> rows)
		{
			this.rows = new List<BarterRow>(rows ?? throw new ArgumentNullException("rows"));
		}

		public BarterRow Find(CargoKey partnerReceives, CargoKey partnerGives)
		{
			foreach (BarterRow row in rows)
			{
				if (row.PartnerReceives == partnerReceives && row.PartnerGives == partnerGives)
				{
					return row;
				}
			}
			return null;
		}
	}

	/// <summary>
	/// The outcome of pricing one exchange. <c>GiveKg == ReceiveKg * Ratio</c> exactly when both
	/// sides are elements; a prefab side is whole units, and its rounding is always down.
	/// </summary>
	public readonly struct Quote
	{
		public bool Accepted { get; }

		/// <summary>A stable code: <see cref="RejectCodes"/>.</summary>
		public string RejectReason { get; }

		/// <summary>Taken from the rocket.</summary>
		public float ReceiveKg { get; }

		/// <summary>Given into the rocket.</summary>
		public float GiveKg { get; }

		public BarterRow Row { get; }

		private Quote(bool accepted, string reason, float receiveKg, float giveKg, BarterRow row)
		{
			Accepted = accepted;
			RejectReason = reason;
			ReceiveKg = receiveKg;
			GiveKg = giveKg;
			Row = row;
		}

		public static Quote Accept(BarterRow row, float receiveKg)
		{
			return new Quote(true, null, receiveKg, receiveKg * row.Ratio, row);
		}

		/// <summary>A whole-unit pair, priced by <see cref="BarterPricePolicy"/> when a side is a prefab.</summary>
		internal static Quote Exact(BarterRow row, float receiveKg, float giveKg)
		{
			return new Quote(true, null, receiveKg, giveKg, row);
		}

		public static Quote Reject(string reason, BarterRow row = null)
		{
			return new Quote(false, reason, 0f, 0f, row);
		}
	}

	/// <summary>The stable reject codes a quote or a commit can carry.</summary>
	public static class RejectCodes
	{
		public const string NoPartner = "no-partner";
		public const string NoRow = "no-row";
		public const string NoCargo = "no-cargo";
		public const string ShortStock = "short-stock";
		public const string NoCapacity = "no-capacity";
		public const string UnderMinLot = "under-min-lot";
		public const string TransferFailed = "transfer-failed";
		public const string NotAtAnchor = "not-at-anchor";
	}

	public interface IPricePolicy
	{
		/// <summary>
		/// Prices <paramref name="request"/> against <paramref name="context"/>'s bays. Pure: it
		/// reads the partner, the request and the bays, and changes none of them.
		/// </summary>
		Quote Quote(ILedgerPartner partner, ExchangeRequest request, ExchangeContext context);
	}

	/// <summary>
	/// The default policy. <c>ReceiveKg</c> is the least of: what the rocket carries of
	/// <c>PartnerReceives</c>; the terms' lot; <c>MaxLotKg</c>; the partner's stock of
	/// <c>PartnerGives</c> over the ratio; the rocket's free capacity for <c>PartnerGives</c>
	/// over the ratio. Under <c>MinLotKg</c> it rejects.
	/// </summary>
	public sealed class BarterPricePolicy : IPricePolicy
	{
		public static readonly BarterPricePolicy Instance = new BarterPricePolicy();

		public Quote Quote(ILedgerPartner partner, ExchangeRequest request, ExchangeContext context)
		{
			if (partner == null)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.NoPartner);
			}
			StandingExchange terms = request.Terms;
			BarterRow row = partner.Barter?.Find(terms.PartnerReceives, terms.PartnerGives);
			if (row == null)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.NoRow);
			}
			float aboard = context.MassAboard(row.PartnerReceives);
			if (aboard <= 0f)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.NoCargo, row);
			}
			float receive = Math.Min(aboard, Math.Min(terms.LotKg, row.MaxLotKg));
			float stock = partner.Available(row.PartnerGives);
			// Short stock is the partner's side: not even one minimum lot's worth to give. Cargo
			// aboard under a minimum lot is the craft's side, UnderMinLot below.
			if (stock <= 0f || stock / row.Ratio < row.MinLotKg)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.ShortStock, row);
			}
			receive = Math.Min(receive, stock / row.Ratio);
			// Room for what comes in. When both sides ride the same bay type (liquid CO2 out,
			// water in), the export frees its own mass before the import lands, so the room is
			// free + receive: with Ratio <= 1 that always fits; above 1 it caps receive at
			// free / (Ratio - 1).
			float free = context.FreeCapacityFor(row.PartnerGives);
			bool shared = context.SameBays(row.PartnerReceives, row.PartnerGives);
			if (shared)
			{
				if (row.Ratio > 1f)
				{
					receive = Math.Min(receive, free / (row.Ratio - 1f));
				}
			}
			else
			{
				if (free <= 0f)
				{
					return global::OniFramework.Logistics.Quote.Reject(RejectCodes.NoCapacity, row);
				}
				receive = Math.Min(receive, free / row.Ratio);
			}
			if (receive <= 0f)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.NoCapacity, row);
			}
			if (receive < row.MinLotKg || receive <= 0f)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.UnderMinLot, row);
			}
			if (!row.PartnerReceives.IsElement || !row.PartnerGives.IsElement)
			{
				return WholeUnits(row, receive, stock, free);
			}
			// Float rounding: receive * ratio may land a hair over stock or room. Shrink receive
			// until the product fits, so the ratio holds exactly and nothing is over-drawn.
			while (receive > 0f && (receive * row.Ratio > stock || receive * row.Ratio > free + (shared ? receive : 0f)))
			{
				receive = BitDecrement(receive);
			}
			if (receive < row.MinLotKg || receive <= 0f)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.UnderMinLot, row);
			}
			return global::OniFramework.Logistics.Quote.Accept(row, receive);
		}

		/// <summary>
		/// The lot when a side is a prefab, which moves in whole units (a seed is never split).
		/// Both rounding steps go down: a prefab the partner gives is floored and the rocket pays
		/// only for it; a prefab the rocket gives is floored, and so is what it buys with it. With
		/// a prefab on both sides the partner keeps the fraction of a unit (less than one).
		/// Never shared bays: <see cref="ExchangeContext.SameBays"/> is false for a prefab side.
		/// </summary>
		private static Quote WholeUnits(BarterRow row, float receive, float stock, float free)
		{
			bool unitsIn = !row.PartnerGives.IsElement;
			bool unitsOut = !row.PartnerReceives.IsElement;
			if (unitsOut)
			{
				receive = (float)Math.Floor(receive + 1e-4f);
			}
			float give = receive * row.Ratio;
			if (unitsIn)
			{
				give = Math.Min((float)Math.Floor(give + 1e-4f), Math.Min((float)Math.Floor(stock), (float)Math.Floor(free)));
				if (!unitsOut)
				{
					receive = Math.Min(receive, give / row.Ratio);
				}
			}
			else
			{
				while (receive > 0f && (receive * row.Ratio > stock || receive * row.Ratio > free))
				{
					receive -= 1f;
				}
				give = receive * row.Ratio;
			}
			if (receive < row.MinLotKg || receive <= 0f || give <= 0f)
			{
				return global::OniFramework.Logistics.Quote.Reject(RejectCodes.UnderMinLot, row);
			}
			return global::OniFramework.Logistics.Quote.Exact(row, receive, give);
		}

		private static float BitDecrement(float x)
		{
			int bits = BitConverter.ToInt32(BitConverter.GetBytes(x), 0);
			return BitConverter.ToSingle(BitConverter.GetBytes(bits - 1), 0);
		}
	}
}
