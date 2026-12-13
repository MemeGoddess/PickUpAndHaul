using System.Linq;

namespace PickUpAndHaul;
public class JobDriver_HaulToInventory : JobDriver
{
	public override bool TryMakePreToilReservations(bool errorOnFailed)
	{
		Log.Message($"{pawn} starting HaulToInventory job: {job.targetQueueA.ToStringSafeEnumerable()}:{job.countQueue.ToStringSafeEnumerable()}");
		pawn.ReserveAsManyAsPossible(job.targetQueueA, job);
		pawn.ReserveAsManyAsPossible(job.targetQueueB, job);
		pawn.Reserve(job.targetB, job, errorOnFailed: false);
		return true;
	}

	//get next, goto, take, check for more. Branches off to "all over the place"
	public override IEnumerable<Toil> MakeNewToils()
	{
		var wait = Toils_General.Wait(2);
		var skipLoading = finishedLoadingToil();
		var pruneQueue = PruneQueue(TargetIndex.A);
		var goToStorage = TargetB.HasThing ? Toils_Goto.GotoThing(TargetIndex.B, PathEndMode.ClosestTouch)
			: Toils_Goto.GotoCell(TargetIndex.B, PathEndMode.ClosestTouch);

		yield return pruneQueue;
		yield return Toils_Jump.JumpIf(skipLoading, () => job.targetQueueA.NullOrEmpty());
		yield return Toils_JobTransforms.ExtractNextTargetFromQueue(TargetIndex.A); //also does count

		yield return CapacityCheck(pruneQueue, goToStorage);
		yield return GotoThing();
		yield return TakeThing();
		yield return Toils_Jump.JumpIf(pruneQueue, () => !job.targetQueueA.NullOrEmpty());
		yield return skipLoading;

		// This causes vast amounts of over-fetching due to a lack of reservations, disable until it can be debugged/fixed/removed
        // This is currently loadbearing for hauling more than 1 stack of things to the same destination due to TryFindBestBetterStorageFor only visiting a destination once
		//Find more to haul, in case things spawned while this was in progess
		yield return FindMoreToHaul();

		//maintain cell reservations on the trip back
		//TODO: do that when we carry things
		//I guess that means TODO: implement carrying the rest of the items in this job instead of falling back on HaulToStorageJob
		yield return goToStorage;

		yield return NextJob();
		yield return wait;
	}

	protected Toil finishedLoadingToil()
	{
		return new Toil
		{
			debugName = nameof(finishedLoadingToil),
		};
	}

	protected Toil PruneQueue(TargetIndex ind)
	{
		return new Toil
		{
			debugName = nameof(PruneQueue),
			initAction = () =>
			{
				var targets = job.targetQueueA;
				if (targets == null)
				{
					return;
				}

				for (var i = targets.Count - 1; i >= 0; i--)
				{
					var ta = targets[i];
					if (ta.HasThing && ta.Thing.Spawned && !ta.Thing.IsForbidden(pawn) && pawn.HasReserved(ta.Thing, job))
					{
						continue;
					}

					targets.RemoveAt(i);
					if (job.countQueue.Count > i)
					{
						job.countQueue.RemoveAt(i);
					}
				}
			},
		};
	}

	protected Toil GotoThing()
	{
		var gotoThing = new Toil
		{
			debugName = nameof(GotoThing),
			initAction = () => pawn.pather.StartPath(TargetThingA, PathEndMode.ClosestTouch),
			defaultCompleteMode = ToilCompleteMode.PatherArrival
		};
		gotoThing.FailOnDespawnedNullOrForbidden(TargetIndex.A);
		return gotoThing;
	}

	protected Toil TakeThing()
	{
		return new Toil
		{
			debugName = nameof(TakeThing),
			initAction = () =>
			{
				var actor = pawn;
				var thing = actor.CurJob.GetTarget(TargetIndex.A).Thing;
				// Toils_Haul.ErrorCheckForCarry can terminate the job, so avoid using it, and just inline it's checks
				if (!thing.SpawnedOrAnyParentSpawned || !thing.Spawned || thing.stackCount == 0)
				{
					return;
				}
				if (ModCompatibilityCheck.CombatExtendedIsActive && IsRequestedPickup(thing)
					&& CompatHelper.CanFitInInventory(actor, thing) < RequestedPickupCount(thing))
				{
					StartRequestedPickupFallback(thing);
					return;
				}
				// debug check
				if (pawn.jobs.curJob.count <= 0)
				{
					Log.Message($"{pawn} Invalid count: " + pawn.jobs.curJob.count + ", setting to 1. Job was " + pawn.jobs.curJob);
					job.count = 1;
				}

				if (pawn.TryAddItemToInventory(thing, job.count, out var canRetryPickup, false))
				{
					// entire thing was picked up
					return;
				}

				if (canRetryPickup <= 0)
				{
					return;
				}

				//thing still remains, so manipulate the queue to make it the next thing to try picking up
				job.GetTargetQueue(TargetIndex.A).Insert(0, thing);
				job.countQueue.Insert(0, thing.stackCount);
			}
		};
	}

	protected Toil FindMoreToHaul()
	{
		return new Toil
		{
			debugName = nameof(FindMoreToHaul),
			initAction = () =>
			{
				var search = new WorkGiver_HaulToInventory.NearbyHaulSearch(WorkGiver_HaulToInventory.GatherHaulables(pawn), 12);
				var checkCeCapacity = ModCompatibilityCheck.CombatExtendedIsActive
					&& pawn.HauledToInventoryComp()?.IsEmpty() == false;

				Job haulMoreJob = null;
				var haulMoreThing = search.TakeClosest(pawn.Position, pawn.Map, PathEndMode.ClosestTouch, TraverseParms.For(pawn),
					t => (!checkCeCapacity || CompatHelper.CanFitInInventory(pawn, t) > 0)
						&& (haulMoreJob = WorkGiverDefs.HaulToInventoryWorker.JobOnThing(pawn, t)) != null);

				//WorkGiver_HaulToInventory found more work nearby
				if (haulMoreThing != null)
				{
					Log.Message($"{pawn} hauling again : {haulMoreThing}:{haulMoreThing.stackCount}");
					if (haulMoreJob == null)
					{
						Verse.Log.Error($"Returned an thing to haul but haul job is missing");
						return;
					}

					if (haulMoreJob.TryMakePreToilReservations(pawn, false))
					{
						pawn.jobs.jobQueue.EnqueueFirst(haulMoreJob, JobTag.Misc);
						EndJobWith(JobCondition.Succeeded);
					}
				}
			}
		};
	}

	protected Toil NextJob()
	{
		return new Toil //Queue next job
		{
			debugName = nameof(NextJob),
			initAction = () =>
			{
				var actor = pawn;
				var curJob = actor.jobs.curJob;
				var storeCell = curJob.targetB;

				var unloadJob = JobMaker.MakeJob(JobDefOfs.UnloadYourHauledInventory, storeCell);
				if (unloadJob.TryMakePreToilReservations(actor, false))
				{
					actor.jobs.jobQueue.EnqueueFirst(unloadJob, JobTag.Misc);
					EndJobWith(JobCondition.Succeeded);
					//This will technically release the cell reservations in the queue, but what can you do
				}
			}
		};
	}

	/// <summary>
	/// Skip pickups that exceed CE's current capacity without dropping the rest of the batch.
	/// </summary>
	public Toil CheckForOverencumberedForCombatExtended() => CapacityCheck(null, null);

	private Toil CapacityCheck(Toil pruneQueue, Toil goToStorage)
	{
		var toil = ToilMaker.MakeToil();

		if (!ModCompatibilityCheck.CombatExtendedIsActive)
		{
			return toil;
		}

		toil.initAction = () =>
		{
			var actor = toil.actor;
			var curJob = actor.jobs.curJob;
			var nextThing = curJob.targetA.Thing;
			var ceCount = CompatHelper.CanFitInInventory(actor, nextThing);

			if (IsRequestedPickup(nextThing) && ceCount < RequestedPickupCount(nextThing))
			{
				StartRequestedPickupFallback(nextThing);
				return;
			}

			if (ceCount > 0)
			{
				return;
			}

			if (pruneQueue != null && !curJob.targetQueueA.NullOrEmpty())
			{
				JumpToToil(pruneQueue);
				return;
			}

			// Finish the loaded batch before considering a single-item fallback.
			if (goToStorage != null && actor.HauledToInventoryComp()?.IsEmpty() == false)
			{
				JumpToToil(goToStorage);
				return;
			}

			var haul = HaulAIUtility.HaulToStorageJob(actor, nextThing, curJob.playerForced);
			if (haul?.TryMakePreToilReservations(actor, false) ?? false)
			{
				actor.jobs.jobQueue.EnqueueFirst(haul, JobTag.Misc);
				EndJobWith(JobCondition.Succeeded);
				return;
			}

			EndJobWith(JobCondition.Incompletable);
		};

		return toil;
	}

	private bool IsRequestedPickup(Thing thing) => job.playerForced && job.targetC.Thing == thing;

	private int RequestedPickupCount(Thing thing) => Math.Min(Math.Max(job.count, 1), thing.stackCount);

	private void StartRequestedPickupFallback(Thing thing)
	{
		// Let the vanilla lookup and queued job use the destinations reserved by this job.
		pawn.ClearReservationsForJob(job);
		var haul = HaulAIUtility.HaulToStorageJob(pawn, thing, true);
		if (haul == null)
		{
			EndJobWith(JobCondition.Incompletable);
			return;
		}

		haul.playerForced = true;
		haul.count = Math.Min(haul.count, RequestedPickupCount(thing));
		pawn.jobs.jobQueue.EnqueueFirst(haul, JobTag.Misc);
		EndJobWith(JobCondition.Succeeded);
	}
}
