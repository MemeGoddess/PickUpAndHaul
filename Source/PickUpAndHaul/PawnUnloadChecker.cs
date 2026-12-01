using JetBrains.Annotations;
using System.Diagnostics.CodeAnalysis;
using Verse.AI.Group;

namespace PickUpAndHaul;
public static class PawnUnloadChecker
{
	public static float EmptyEncumbrancePercent = 0.9f;
	public static float EmptyTicksForRotables = 3000;

	extension(Pawn pawn)
	{
		public bool isAutoUnloadInventoryAllowed()
		{
			return pawn.Faction == Faction.OfPlayerSilentFail
			       && pawn.GetLord() == null
			       && Settings.IsAllowedRace(pawn.RaceProps)
			       && pawn.inventory.innerContainer != null
			       && pawn.inventory.innerContainer.Count != 0;
		}

		[CanBeNull]
		public Job CheckIfPawnShouldUnloadInventoryAsJob(bool forced)
		{
			if (pawn == null || !pawn.isAutoUnloadInventoryAllowed())
			{
				return null;
			}
			
			var itemsTakenToInventory = pawn.HauledToInventoryComp();
			if (itemsTakenToInventory == null || itemsTakenToInventory.IsEmpty())
			{
				return null;
			}
			
			// Multiplayer: MakeJob consumes a unique job ID, so it must only run when the pawn really has hauled items to unload.
			if (forced || MassUtility.EncumbrancePercent(pawn) >= EmptyEncumbrancePercent)
			{
				var job = JobMaker.MakeJob(JobDefOfs.UnloadYourHauledInventory, pawn);
				if (job.TryMakePreToilReservations(pawn, false))
					return job;
			}
			
			foreach (var thing in pawn.inventory.innerContainer)
			{
				var compRottable = thing.TryGetComp<CompRottable>();
				if (!(compRottable?.TicksUntilRotAtCurrentTemp < EmptyTicksForRotables))
				{
					continue;
				}

				var job = JobMaker.MakeJob(JobDefOfs.UnloadYourHauledInventory, pawn);
				return job;
			}
			
			if (Find.TickManager.TicksGame % 50 == 0 && pawn.inventory.innerContainer.Count < itemsTakenToInventory.GetHashSet().Count)
			{
				Verse.Log.Warning($"[PickUpAndHaul] {pawn} inventory was found out of sync with haul index. Pawn will drop their inventory.");
				itemsTakenToInventory.Clear();
				pawn.inventory.UnloadEverything = true;
			}
			return null;
		}

		public void CheckIfPawnShouldUnloadInventory(bool forced = false)
		{
			var job = pawn.CheckIfPawnShouldUnloadInventoryAsJob(forced);
			if (job != null)
				pawn.jobs.jobQueue.EnqueueFirst(job, JobTag.Misc);
		}
	}
}
