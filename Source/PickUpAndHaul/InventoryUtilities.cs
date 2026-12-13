using System.Linq;
using System.Runtime.CompilerServices;
using Waylith.Injection;

namespace PickUpAndHaul;

public static class InventoryUtilities
{
	internal static double FreeInventoryMass(Pawn pawn)
	{
		double heldMass = MassUtility.GearMass(pawn);
		foreach (var item in pawn.inventory.innerContainer)
		{
			heldMass += item.stackCount * (double)item.GetStatValue(StatDefOf.Mass);
		}
		return Math.Max(MassUtility.Capacity(pawn) - heldMass, 0d);
	}

	internal static int CountThatFits(double freeMass, float unitMass, int requested)
	{
		// Keep the mass sum precise and apply the game's float precision only at the count boundary.
		return unitMass > 0f ? (int)Math.Min(requested, MathF.Floor((float)freeMass / unitMass)) : requested;
	}

	extension(Thing thing)
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool IsNotCorpseOrAllowed() => Settings.AllowCorpses || thing is not Corpse;
	}

	extension(Pawn pawn)
	{
		[InjectedField]
		public CompHauledToInventory HauledToInventoryCompField
		{
			get => null;
			set => throw new NotImplementedException();
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public CompHauledToInventory HauledToInventoryComp()
		{
			if (pawn == null)
			{
				return null;
			}

			pawn.HauledToInventoryCompField ??= pawn.TryGetComp<CompHauledToInventory>();
			return pawn.HauledToInventoryCompField;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool HasHauledThingInInventory(Thing thing)
		{
			return pawn.HauledToInventoryComp()?.Contains(thing) ?? false;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool TryAddItemToInventoryForStashing(Thing thing)
		{
			return pawn.TryAddItemToInventory(thing, thing.stackCount, out _, true, useHaulMass: false);
		}

		public bool TryAddItemToInventory(Thing thing, int pickupCount, out int remainingToPickup, bool tooHeavyMsg = true)
			=> pawn.TryAddItemToInventory(thing, pickupCount, out remainingToPickup, tooHeavyMsg, useHaulMass: true);

		private bool TryAddItemToInventory(Thing thing, int pickupCount, out int remainingToPickup, bool tooHeavyMsg, bool useHaulMass)
		{
			remainingToPickup = 0;
			var inventory = pawn.inventory.innerContainer;
			if (thing == null
			    || thing.Destroyed
			    || thing.stackCount == 0
			    || thing is Pawn)
			{
				// skip with no message
				return false;
			}

			if (!Settings.AllowCorpses && thing is Corpse
			    || pawn.IsQuestLodger()
			    // tryAdd can fail but absorb stack count, so verify the entire stack can fit
			    || inventory.Count >= inventory.maxStacks
			   )
			{
				Log.Message($"{pawn} can't put {thing} into inventory");
				return false;
			}

			var comp = pawn.HauledToInventoryComp();
			if (comp == null)
			{
				Log.Message($"{pawn} does not have HauledToInventoryComp, skipping inventory handling");
				return false;
			}

			// Auto-stashing preserves vanilla's pickup rules. Planned hauls use the planner's mass calculation.
			var countToPickUp = useHaulMass
				? CountThatFits(FreeInventoryMass(pawn), thing.GetStatValue(StatDefOf.Mass), pickupCount)
				: Mathf.Min(pickupCount, MassUtility.CountToPickUpUntilOverEncumbered(pawn, thing));
			if (ModCompatibilityCheck.CombatExtendedIsActive)
			{
				countToPickUp = Mathf.Min(countToPickUp, CompatHelper.CanFitInInventory(pawn, thing));
			}
			// non-player pawns might have reduced the stack-count
			countToPickUp = Mathf.Min(countToPickUp, thing.stackCount);
			if (countToPickUp <= 0)
			{
				remainingToPickup = 0;
				if (tooHeavyMsg)
				{
					Log.Message($"{pawn} can't put {thing} into inventory as it is too heavy");
				}

				return false;
			}

			// TryAdd can merge into any matching stack. If one is personal, keep this
			// pickup separate so it stays tracked without unloading the pawn's own items.
			var hauled = comp.GetHashSet();
			var shouldMerge = hauled.Any(x => x.def == thing.def)
				&& !inventory.Any(x => x.def == thing.def && !hauled.Contains(x));
			// always use splitOff as this avoids needing to touch TryTransferToContainer which behaves very differently to TryAdd in its failure modes
			var splitThing = thing.SplitOff(countToPickUp);
			remainingToPickup = thing.stackCount;
			if (!inventory.TryAdd(splitThing, shouldMerge))
			{
				Log.Message($"{pawn} failed to stash {thing}:{countToPickUp} into inventory");
				// prevent retries
				remainingToPickup = 0;
				return false;
			}

			// on merge; splitThing.stackCount can be between 0 and countToPickUp
			// the ThingOwner API does not permit determining where the merged stacks went
			comp.RegisterHauledItem(splitThing);

			CompatHelper.UpdateInventory(pawn);

			Log.Message($"{pawn} stash {thing}:{countToPickUp} into inventory");
			
			if (!thing.Spawned && thing != splitThing && thing.stackCount > 0)
				return false;

			return true;
		}

		public void TryDropThing(Thing thing, int count, bool forbidden = false)
		{
			pawn.inventory.innerContainer.TryDrop(thing, ThingPlaceMode.Near, count, out thing);
			thing.SetForbidden(forbidden, false);
			CompatHelper.UpdateInventory(pawn);

			if (forbidden || !thing.Spawned || thing.def.alwaysHaulable || !thing.def.EverHaulable || thing.IsInAnyStorage())
			{
				return;
			}

			var designationManager = thing.Map.designationManager;
			if (designationManager.DesignationOn(thing, DesignationDefOf.Haul) == null)
			{
				designationManager.AddDesignation(new Designation(thing, DesignationDefOf.Haul));
			}
		}
	}
}
