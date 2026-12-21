using System.Linq;
using System.Runtime.CompilerServices;
using Waylith.Injection;

namespace PickUpAndHaul;

public static class InventoryUtilities
{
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
			return pawn.TryAddItemToInventory(thing, thing.stackCount, out _);
		}

		public bool TryAddItemToInventory(Thing thing, int pickupCount, out int remainingToPickup, bool tooHeavyMsg = true)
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

			// the vanilla count divides by the mass, so a weightless thing would come back as a negative count
			var countToPickUp = thing.GetStatValue(StatDefOf.Mass) <= 0f
				? pickupCount
				: Mathf.Min(pickupCount, MassUtility.CountToPickUpUntilOverEncumbered(pawn, thing));
			if (ModCompatibilityCheck.CombatExtendedIsActive)
			{
				countToPickUp = CompatHelper.CanFitInInventory(pawn, thing);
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

		var shouldMerge = comp.GetHashSet().Any(x => x.def == thing.def);
		// ThingOwner.TryAdd merges before checking maxStacks. At the stack limit, allow only
		// complete merges; otherwise a failed TryAdd can still absorb part of the split stack.
		if (inventory.Count >= inventory.maxStacks)
		{
			if (!shouldMerge)
			{
				return false;
			}

			var mergeCapacity = inventory
				.Where(existing => existing.CanStackWith(thing))
				.Sum(existing => Math.Max(0, existing.def.stackLimit - existing.stackCount));
			if (mergeCapacity < countToPickUp)
			{
				return false;
			}
		}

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
