using System;

namespace OniFramework
{
	/// <summary>
	/// The 200 ms sim tick and the generator tick as events, so mods and the
	/// framework share one patch on <c>Game.UnsafeSim200ms</c> and one on
	/// <c>EnergyGenerator.EnergySim200ms</c>. Subscribe from the mod's
	/// <c>OnLoad</c>. Each event owns one patch, applied at its first subscription; handlers run in
	/// subscription order, and one that throws is logged and skipped (<see cref="HookList{T}"/>).
	/// </summary>
	public static class SimTick
	{
		/// <summary>The handler type of the generator events.</summary>
		public delegate void GeneratorHandler(EnergyGenerator generator, float dt);

		// Declared in the patch table.
		private static readonly HookList<Action<float>> after200ms = new HookList<Action<float>>("SimTick.After200ms",
			h => { PatchTable.Declare(PatchTable.OwnerOf(typeof(SimTick).Assembly), typeof(Game), "UnsafeSim200ms", null,
				PatchKind.Postfix, typeof(SimTick), nameof(UnsafeSim200msPostfix), PatchFlags.Lazy); });

		private static readonly HookList<GeneratorHandler> generatorTicking = new HookList<GeneratorHandler>(
			"SimTick.GeneratorTicking",
			h => { PatchTable.Declare(PatchTable.OwnerOf(typeof(SimTick).Assembly), typeof(EnergyGenerator), "EnergySim200ms", null,
				PatchKind.Prefix, typeof(SimTick), nameof(EnergySim200msPrefix), PatchFlags.Lazy); });

		private static readonly HookList<GeneratorHandler> generatorTicked = new HookList<GeneratorHandler>(
			"SimTick.GeneratorTicked",
			h => { PatchTable.Declare(PatchTable.OwnerOf(typeof(SimTick).Assembly), typeof(EnergyGenerator), "EnergySim200ms", null,
				PatchKind.Postfix, typeof(SimTick), nameof(EnergySim200msPostfix), PatchFlags.Lazy); });

		/// <summary>After <c>Game.UnsafeSim200ms</c>, with its dt: once per sim tick, after the game has
		/// sent the tick's messages to the sim.</summary>
		public static event Action<float> After200ms
		{
			add { after200ms.Add(value); }
			remove { after200ms.Remove(value); }
		}

		/// <summary>Before each <c>EnergyGenerator.EnergySim200ms</c>, with the generator and dt.</summary>
		public static event GeneratorHandler GeneratorTicking
		{
			add { generatorTicking.Add(value); }
			remove { generatorTicking.Remove(value); }
		}

		/// <summary>After each <c>EnergyGenerator.EnergySim200ms</c>, with the generator and dt.</summary>
		public static event GeneratorHandler GeneratorTicked
		{
			add { generatorTicked.Add(value); }
			remove { generatorTicked.Remove(value); }
		}

		private static void UnsafeSim200msPostfix(float dt)
		{
			foreach (Action<float> a in after200ms.Handlers)
			{
				try
				{
					a(dt);
				}
				catch (Exception e)
				{
					after200ms.Fail(a, e);
				}
			}
		}

		private static void EnergySim200msPrefix(EnergyGenerator __instance, float dt)
		{
			Run(generatorTicking, __instance, dt);
		}

		private static void EnergySim200msPostfix(EnergyGenerator __instance, float dt)
		{
			Run(generatorTicked, __instance, dt);
		}

		private static void Run(HookList<GeneratorHandler> hook, EnergyGenerator generator, float dt)
		{
			foreach (GeneratorHandler h in hook.Handlers)
			{
				try
				{
					h(generator, dt);
				}
				catch (Exception e)
				{
					hook.Fail(h, e);
				}
			}
		}
	}
}
