using System.Reflection;
using HarmonyLib;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection.Emit;
using Verse.AI.Group;

namespace PickUpAndHaul;
[StaticConstructorOnStartup]
[SuppressMessage("ReSharper", "InconsistentNaming", Justification = "Harmony magic paramter names")]
static class HarmonyPatches
{
	private static readonly PropertyInfo p_StashInsteadOfDropOnNewJob = AccessTools.Property(typeof(Settings), nameof(Settings.StashInsteadOfDropOnNewJob));
	private static readonly PropertyInfo p_StashOnHarvest = AccessTools.Property(typeof(Settings), nameof(Settings.StashOnHarvest));
	private static readonly PropertyInfo p_StashOnMiningFinish = AccessTools.Property(typeof(Settings), nameof(Settings.StashOnMiningFinish));
	private static MethodInfo CEIsItemQuestLockedMethod;
	private static bool CE_CheckingInventory = false;
	public static readonly List<(Type, string, PropertyInfo)> knownMethodsWhichTriggerCarryDrops =
	[
		// start of job, do not drop carried things
		(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob), p_StashInsteadOfDropOnNewJob), // direct call
		// *end* of job, do not drop carried things
		ModCompatibilityCheck.CommonSenseIsActive 
			? ((AccessTools.TypeByName("CommonSense.PCT") ?? AccessTools.TypeByName("CommonSense.Patches.PCT")), "SneakyMoveToInventory", p_StashInsteadOfDropOnNewJob) 
			: (typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.CleanupCurrentJob), p_StashInsteadOfDropOnNewJob), // direct call
		// don't drop carried stuff on instructed to fill a biosculpter pod
		(typeof(JobDriver_CarryToBiosculpterPod), nameof(JobDriver_CarryToBiosculpterPod.DropCarryToGrabIngredients), p_StashInsteadOfDropOnNewJob), // delegate
		// don't drop carried stuff on entering a portal
		(typeof(JobDriver_EnterPortal), nameof(JobDriver_EnterPortal.MakeNewToils), p_StashInsteadOfDropOnNewJob), // yield
		// do not drop the book on the floor, hold onto it
		(typeof(JobDriver_Reading), nameof(JobDriver_Reading.MakeNewToils), p_StashInsteadOfDropOnNewJob), // yield
		// left-over reloading
		(typeof(JobDriver_Reload), nameof(JobDriver_Reload.MakeNewToils), p_StashInsteadOfDropOnNewJob), // yield
		(typeof(PawnFlyer), nameof(PawnFlyer.MakeFlyer), p_StashInsteadOfDropOnNewJob), // direct call
		// drafting drops whatever is being carried on the ground
		(typeof(Pawn_DraftController), "set_" + nameof(Pawn_DraftController.Drafted), p_StashInsteadOfDropOnNewJob), // direct call
		// carrying a thing which isn't for the job
		(typeof(JobDriver_HaulToCell), nameof(JobDriver_HaulToCell.MakeNewToils), p_StashInsteadOfDropOnNewJob), // yield + delegate
	];

	public static readonly List<(Type, string, PropertyInfo)> knownMethodsWhichTriggerTryPlaceThing =
	[
		// plant harvesting finishing
		(typeof(JobDriver_PlantWork), nameof(JobDriver_PlantWork.MakeNewToils), p_StashOnHarvest),

		// mining results
		(typeof(Mineable), nameof(Mineable.TrySpawnYield), p_StashOnMiningFinish),
	];

	static HarmonyPatches()
	{
		var harmony = new Harmony("mehni.rimworld.pickupandhaul.main");
#if DEBUG
		Harmony.DEBUG = true;
#endif
#if DEBUG_EXTRA_LOGS
		foreach (var keyValuePair in StashToInventoryOnDrop)
		{
			harmony.Patch(keyValuePair.Key,
				prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(TraceDropCarriedThingPrefix)),
				postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(TraceDropCarriedThingPostfix))
			);
		}
#endif

		if (!ModCompatibilityCheck.CombatExtendedIsActive)
		{
			harmony.Patch(original: AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.GetMaxAllowedToPickUp), new[] { typeof(Pawn), typeof(ThingDef) }),
				prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(MaxAllowedToPickUpPrefix)));

			harmony.Patch(original: AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.CanPickUp)),
				prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(CanBeMadeToDropStuff)));
		}
		else
		{
			var util_holdTracker = AccessTools.TypeByName("CombatExtended.Utility_HoldTracker");
			var util_loadouts = AccessTools.TypeByName("CombatExtended.Utility_Loadouts");
			var iTab_inventory = AccessTools.TypeByName("CombatExtended.ITab_Inventory");
			
			var getAnythingForDrop = AccessTools.Method(util_holdTracker, "GetAnythingForDrop", [typeof(Pawn), typeof(Thing).MakeByRefType(), typeof(int).MakeByRefType()]);
			harmony.Patch(original: getAnythingForDrop,
				prefix: AccessTools.Method(typeof(HarmonyPatches), nameof(CE_GetAnythingForDrop_Prefix)),
				finalizer: AccessTools.Method(typeof(HarmonyPatches), nameof(CE_GetAnythingForDrop_Finalizer)));

			var getExcessEquipment = AccessTools.Method(util_holdTracker, "GetExcessEquipment");
			harmony.Patch(original: getExcessEquipment,
				prefix: AccessTools.Method(typeof(HarmonyPatches), nameof(CE_GetAnythingForDrop_Prefix)),
				finalizer: AccessTools.Method(typeof(HarmonyPatches), nameof(CE_GetAnythingForDrop_Finalizer)));
			
			var getExcessThing = AccessTools.Method(util_holdTracker, "GetExcessThing");
			harmony.Patch(original: getExcessThing,
				prefix: AccessTools.Method(typeof(HarmonyPatches), nameof(CE_GetAnythingForDrop_Prefix)),
				finalizer: AccessTools.Method(typeof(HarmonyPatches), nameof(CE_GetAnythingForDrop_Finalizer)));
			
			harmony.Patch(original: AccessTools.Method(util_loadouts, "IsItemQuestLocked"),
				prefix: AccessTools.Method(typeof(HarmonyPatches), nameof(CE_IsItemQuestLocked)));
			
			harmony.Patch(original: AccessTools.Method(iTab_inventory, "DrawThingRowCE"),
				transpiler: new HarmonyMethod(typeof(HarmonyPatches), nameof(GearTabHighlightTranspiler)));
		}

		if (ModCompatibilityCheck.NiceInventoryIsActive)
		{
			var inventoryItemType = AccessTools.TypeByName("NiceInventoryTab.InventoryItem");
			var newInventoryItemType = AccessTools.TypeByName("NiceInventoryTab.NewInventoryItem");
			var oldDraw = AccessTools.Method(inventoryItemType, "DrawIcon");
			var newDraw = AccessTools.Method(newInventoryItemType, "Draw");

			harmony.Patch(original: oldDraw,
				transpiler: AccessTools.Method(typeof(HarmonyPatches), nameof(NiceInv_DrawIcon_Transpiler)));
			harmony.Patch(original: newDraw,
				transpiler: AccessTools.Method(typeof(HarmonyPatches), nameof(NiceInv_DrawIcon_Transpiler)));
		}

		harmony.Patch(original: AccessTools.Method(typeof(JobGiver_DropUnusedInventory), nameof(JobGiver_DropUnusedInventory.TryGiveJob)),
			postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(DropUnusedInventory_PostFix)));

		harmony.Patch(original: AccessTools.Method(typeof(JobDriver_HaulToCell), nameof(JobDriver_HaulToCell.MakeNewToils)),
			postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(JobDriver_HaulToCell_PostFix)));

		harmony.Patch(original: AccessTools.Method(typeof(Pawn_InventoryTracker), nameof(Pawn_InventoryTracker.Notify_ItemRemoved)),
			postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Pawn_InventoryTracker_PostFix)));

		harmony.Patch(original: AccessTools.Method(typeof(JobGiver_DropUnusedInventory), nameof(JobGiver_DropUnusedInventory.Drop)),
			prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Drop_Prefix)));

		// colonists idle
		harmony.Patch(original: AccessTools.Method(typeof(JobGiver_Idle), nameof(JobGiver_Idle.TryGiveJob)),
			postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Idle_Postfix)));
		// mech idle (triggers between jobs)
		harmony.Patch(original: AccessTools.Method(typeof(JobGiver_GetEnergy_Charger), nameof(JobGiver_GetEnergy.TryGiveJob)),
			postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(GetEnergy_Charger_Postfix)));
		// mech/animal idle
		harmony.Patch(original: AccessTools.Method(typeof(JobGiver_Wander), nameof(JobGiver_Wander.TryGiveJob)),
			postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Idle_Postfix)));
		
		// pawn sleep
		harmony.Patch(original: AccessTools.Method(typeof(JobGiver_GetRest), nameof(JobGiver_GetRest.TryGiveJob)),
			prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Idle_Prefix)));

		harmony.Patch(original: AccessTools.Method(typeof(ITab_Pawn_Gear), nameof(ITab_Pawn_Gear.DrawThingRow)),
			transpiler: new HarmonyMethod(typeof(HarmonyPatches), nameof(GearTabHighlightTranspiler)));

		harmony.Patch(original: AccessTools.Method(typeof(WorkGiver_Haul), nameof(WorkGiver_Haul.ShouldSkip)),
			prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(SkipCorpses_Prefix)));

		harmony.Patch(AccessTools.Method(typeof(JobGiver_Haul), nameof(JobGiver_Haul.TryGiveJob)),
			transpiler: new(typeof(HarmonyPatches), nameof(JobGiver_Haul_TryGiveJob_Transpiler)));

		harmony.Patch(AccessTools.Method(typeof(ThingOwner<Thing>), nameof(ThingOwner.TryAdd), new[] { typeof(Thing), typeof(bool) }),
			prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(InventoryTryAdd_Prefix)));

		var stashInventoryOnDropTranspiler = new HarmonyMethod(typeof(HarmonyPatches), nameof(StashToInventoryOnDropTranspiler));
		foreach (var (type, methodPrefix, featureFlag) in knownMethodsWhichTriggerCarryDrops)
		{
			ApplyTranspilerForEnumerationMethods(harmony, type, methodPrefix, stashInventoryOnDropTranspiler, featureFlag);
		}

		var placeItemInInventoryTranspiler = new HarmonyMethod(typeof(HarmonyPatches), nameof(StashInventoryOnPlaceTranspiler));
		foreach (var (type, methodPrefix, featureFlag) in knownMethodsWhichTriggerTryPlaceThing)
		{
			ApplyTranspilerForEnumerationMethods(harmony, type, methodPrefix, placeItemInInventoryTranspiler, featureFlag);
		}
		
		ApplyTranspilerForBillCompletionStashing(harmony, typeof(Toils_Recipe), nameof(Toils_Recipe.FinishRecipeAndStartStoringProduct));
		
		harmony.Patch(
			original: AccessTools.Method(typeof(RecipeWorkerCounter), nameof(RecipeWorkerCounter.CountProducts)),
			transpiler: new HarmonyMethod(typeof(HarmonyPatches), nameof(AddPendingDropsToBillCount)));
		harmony.Patch(
			original: AccessTools.Method(typeof(RecipeWorkerCounter_MakeStoneBlocks), nameof(RecipeWorkerCounter_MakeStoneBlocks.CountProducts)),
			transpiler: new HarmonyMethod(typeof(HarmonyPatches), nameof(AddPendingDropsToThingDefBillCount)));
		harmony.Patch(
			original: AccessTools.Method(typeof(RecipeWorkerCounter_ButcherAnimals), nameof(RecipeWorkerCounter_ButcherAnimals.CountProducts)),
			transpiler: new HarmonyMethod(typeof(HarmonyPatches), nameof(AddPendingDropsToThingDefBillCount)));

		Verse.Log.Message("PickUpAndHaul v1.1.2¼ welcomes you to RimWorld with pointless logspam.");
	}

#if DEBUG_EXTRA_LOGS
	private static void TraceDropCarriedThingPrefix(Pawn_CarryTracker __instance, ref Thing __state)
	{
		if (Settings.StashInsteadOfDropOnNewJob)
		{
			__state = __instance.CarriedThing;
		}
	}

	private static void TraceDropCarriedThingPostfix(Pawn_CarryTracker __instance, bool __result, Thing __state)
	{
		if (__result && __state != null && Settings.StashInsteadOfDropOnNewJob)
		{
			Log.Message($"[PickUpAndHaul] {__instance.pawn} dropped {__state}");
		}
	}
#endif

	// Used in the ApplyTranspilerForEnumerationMethods => multiMethodReplacer call chain to bake the feature flag fetch into the IL
	private static PropertyInfo CurrentFeatureFlag;
	// Used by multiMethodReplacer to signal a patch was applied at all
	private static bool BulkTranspilerAppliedAtOnce;

	public static void ApplyTranspilerForEnumerationMethods(Harmony harmony, Type type, string methodPrefix, HarmonyMethod Transpiler, PropertyInfo featureFlag)
	{
		BulkTranspilerAppliedAtOnce = false;
		CurrentFeatureFlag = featureFlag;
		const BindingFlags bindingFlags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		var prefix = $"<{methodPrefix}>";
		foreach (var methodInfo in type.GetMethods(bindingFlags))
		{
			// delegate or direct method
			if (!methodInfo.IsAbstract && (methodInfo.Name == methodPrefix || methodInfo.Name.StartsWith(prefix)))
			{
				Log.Info($"[PickUpAndHaul] Patching {type.Name}.{methodInfo.Name}");
				harmony.Patch(methodInfo, transpiler: Transpiler);
			}
		}

		// IEnumerable support
		foreach (var nestedType in type.GetNestedTypes(BindingFlags.NonPublic))
		{
			// delegate+IEnumerable support
			foreach (var methodInfo in nestedType.GetMethods(bindingFlags))
			{
				if (!methodInfo.IsAbstract && methodInfo.Name.StartsWith(prefix))
				{
					Log.Info($"[PickUpAndHaul] Patching {type.Name}.{nestedType.Name}.{methodInfo.Name}");
					harmony.Patch(methodInfo, transpiler: Transpiler);
				}
			}

			var moveNextInfo = nestedType.GetMethod(nameof(IEnumerator.MoveNext), bindingFlags | BindingFlags.FlattenHierarchy);
			if (moveNextInfo != null && !moveNextInfo.IsAbstract)
			{
				Log.Info($"[PickUpAndHaul] Patching {type.Name}.{nestedType.Name}.{moveNextInfo.Name}");
				harmony.Patch(moveNextInfo, transpiler: Transpiler);
			}
		}

		if (!BulkTranspilerAppliedAtOnce)
		{
			Verse.Log.Error($"[PickUpAndHaul] Failed to patch {type}.{methodPrefix}");
		}
	}

	private static bool Drop_Prefix(Pawn pawn, Thing thing) => !pawn.HasHauledThingInInventory(thing);
	
	
	public static void ApplyTranspilerForBillCompletionStashing(Harmony harmony, Type type, string methodPrefix)
	{
		BulkTranspilerAppliedAtOnce = false;
		const BindingFlags bindingFlags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		var prefix = $"<{methodPrefix}>";
		foreach (var methodInfo in type.GetNestedTypes(BindingFlags.NonPublic).SelectMany(x => x.GetMethods(bindingFlags)))
		{
			if (methodInfo.IsAbstract || (methodInfo.Name != methodPrefix && !methodInfo.Name.StartsWith(prefix))) 
				continue;
			
			Log.Info($"[PickUpAndHaul] Patching {type.Name}.{methodInfo.Name} for Bill stashing");
			harmony.Patch(methodInfo, transpiler: new HarmonyMethod(StashToInventoryOnBillFinishTranspiler));
		}
	}


	private static IEnumerable<CodeInstruction> StashToInventoryOnBillFinishTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator ilGenerator)
	{
		var stashToInventoryOnBillFinish = instructions.ToList();
		
		var matcher = new CodeMatcher(stashToInventoryOnBillFinish, ilGenerator);
		matcher.MatchStartForward([
			new CodeMatch(OpCodes.Ldloc_1),
			new CodeMatch(OpCodes.Ldfld, AccessTools.Field(typeof(Job), nameof(Job.bill))),
			new CodeMatch(OpCodes.Callvirt, AccessTools.Method(typeof(Bill), nameof(Bill.GetStoreMode))),
			new CodeMatch(OpCodes.Ldsfld, AccessTools.Field(typeof(BillStoreModeDefOf), nameof(BillStoreModeDefOf.DropOnFloor))),
			new CodeMatch(OpCodes.Bne_Un)
		]);

		if (matcher.IsInvalid)
			return stashToInventoryOnBillFinish;

		var loadStoreMode = matcher.Instructions(3);
		
		var thingListMatcher = new CodeMatcher(stashToInventoryOnBillFinish, ilGenerator);
		thingListMatcher.MatchStartForward([
			new CodeMatch(OpCodes.Ldloc_S),
			new CodeMatch(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(List<Thing>), nameof(List<Thing>.Count))),
			new CodeMatch(OpCodes.Brtrue_S)
		]);

		if (thingListMatcher.IsInvalid)
		{
			Verse.Log.Error("Unable to find ThingList after matching BillStoreModeDef DropOnFloor");
			return stashToInventoryOnBillFinish;
		}

		var loadThingList = FishTranspiler.Copy(thingListMatcher.Instruction).ToInstruction();

		var notStashToInventoryModeLabel = ilGenerator.DefineLabel();
		matcher.Instruction.labels.Add(notStashToInventoryModeLabel);

		matcher.Insert(
		[
			.. loadStoreMode,
			new CodeInstruction(OpCodes.Ldsfld, AccessTools.Field(typeof(BillStoreModeDefs), nameof(BillStoreModeDefs.PUAH_StashToInventoryOption))),
			new CodeInstruction(OpCodes.Bne_Un, notStashToInventoryModeLabel),
			
			loadThingList,
			new CodeInstruction(OpCodes.Ldloc_0), // Pawn
			new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(HarmonyPatches), nameof(StashToInventoryOnBillFinish))),
			new CodeInstruction(OpCodes.Ret)
			
		]);

		BulkTranspilerAppliedAtOnce = true;
		return matcher.Instructions();
	}

	private static void StashToInventoryOnBillFinish(List<Thing> thingList, Pawn actor)
	{
		if (actor == null)
		{
			Verse.Log.Error("Pawn finishing bill is null, unable to stash or place items");
			return;
		}
		
		foreach (var thing in thingList)
		{
			if(actor.TryAddItemToInventoryForStashing(thing))
				continue;

			if(!GenPlace.TryPlaceThing(thing, actor.Position, actor.Map, ThingPlaceMode.Near))
				Verse.Log.Error($"{actor} could not drop recipe product {thing} near {actor.Position} or in their inventory");
		}
	}

	private static void Pawn_InventoryTracker_PostFix(Pawn_InventoryTracker __instance, Thing item) => __instance.pawn.HauledToInventoryComp()?.UnregisterHauledItem(item);

	private static void JobDriver_HaulToCell_PostFix(JobDriver_HaulToCell __instance)
	{
		var pawn = __instance.pawn;
		if (__instance.job.haulMode == HaulMode.ToCellStorage
			&& pawn.carryTracker.CarriedThing.IsNotCorpseOrAllowed())
		{
			pawn.CheckIfPawnShouldUnloadInventory(true);
		}
	}

	public static void Idle_Postfix(Pawn pawn) => pawn.CheckIfPawnShouldUnloadInventory(true);

	public static bool Idle_Prefix(Pawn pawn, ref Job __result)
	{
		if (pawn.Downed || 
		    pawn.InMentalState || 
		    pawn.needs?.rest?.CurCategory == RestCategory.Exhausted ||
		    HealthAIUtility.ShouldSeekMedicalRestUrgent(pawn))
			return true;
		
		var job = pawn.CheckIfPawnShouldUnloadInventoryAsJob(true);
		if (job == null)
			return true;

		__result = job;
		return false;
	} 

	public static void GetEnergy_Charger_Postfix(Pawn pawn) => pawn.CheckIfPawnShouldUnloadInventory();

	public static void DropUnusedInventory_PostFix(Pawn pawn) => pawn.CheckIfPawnShouldUnloadInventory();

	public static bool MaxAllowedToPickUpPrefix(Pawn pawn, ref int __result)
	{
		if (!Settings.AlwaysAllowPickup)
		{
			return true;
		}

		__result = int.MaxValue;
		return pawn.IsQuestLodger();
	}

	public static bool CanBeMadeToDropStuff(Pawn pawn, ref bool __result)
	{
		if (!Settings.AlwaysAllowPickup)
		{
			return true;
		}

		__result = !pawn.IsQuestLodger();
		return false;
	}

	public static void CE_GetAnythingForDrop_Prefix() => CE_CheckingInventory = true;
	public static void CE_GetAnythingForDrop_Finalizer() => CE_CheckingInventory = false;
	public static bool CE_IsItemQuestLocked(Pawn pawn, Thing thing, ref bool __result)
	{
		if (!CE_CheckingInventory)
			return true;
		
		var comp = pawn.HauledToInventoryCompField;
		if (comp == null)
			return true;
		
		__result = comp.Contains(thing);
		return false;
	}

	public static IEnumerable<CodeInstruction> NiceInv_DrawIcon_Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
	{
		const string errorMessage =
			"[PickUpAndHaul] Failed to patch Nice Inventory. This is only used for coloring and totally harmless, but you might wanna know anyway\n{0}";
		var codeInstructions = instructions.ToList();
		var inventoryItemType = method.DeclaringType;
		if (inventoryItemType == null)
		{
			Verse.Log.Error(errorMessage.Formatted("Unable to find 'NiceInventoryTab.InventoryItem' type"));
			return codeInstructions;
		}
		var field = inventoryItemType.Name.Contains("NewInventoryItem") ? "item" : "Item";
		
		var assetsType = AccessTools.TypeByName("NiceInventoryTab.Assets");
		var labelShadowed = AccessTools.Method(assetsType, "LabelShadowed");
		
		var ColorWhite = AccessTools.PropertyGetter(typeof(Color), nameof(Color.white));
		
		var matcher = new CodeMatcher(codeInstructions);

		matcher.MatchStartForward(new CodeMatch(x => x.Calls(labelShadowed)));
		matcher.MatchStartBackwards(new CodeMatch(x => x.Calls(ColorWhite)));

		if (matcher.IsInvalid)
		{
			Verse.Log.Error(errorMessage.Formatted("Unable to find `Color.white` to inject at"));
			return codeInstructions;
		}

		matcher.RemoveInstruction();
		matcher.InsertAndAdvance([
			FishTranspiler.This,
			FishTranspiler.LoadField(inventoryItemType, "pawn"),
			FishTranspiler.This,
			FishTranspiler.LoadField(inventoryItemType, field),
			FishTranspiler.Call(GetColorForHauled)
		]);

		return matcher.Instructions();
	}

	public static bool SkipCorpses_Prefix(WorkGiver_Haul __instance, ref bool __result, Pawn pawn)
	{
		if (__instance is not WorkGiver_HaulCorpses)
		{
			return true;
		}

		if (Settings.AllowCorpses //Don't use the vanilla HaulCorpses WorkGiver if PUAH is allowed to haul those
			|| pawn.Map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).Count < 1) //...or if there are no corpses to begin with. Indeed Tynan did not foresee this situation
		{
			__result = true;
			return false;
		}

		return true;
	}


	/// <summary>
	/// Credit to zzyxzz's continuation/fork, adjusted to remove multiple loops over the ThingOwner
	/// </summary>
	private static bool InventoryTryAdd_Prefix(ThingOwner __instance, Thing item, ref bool canMergeWithExistingStacks, ref bool __result)
	{
		if (!canMergeWithExistingStacks || item == null || __instance.Owner is not Pawn_InventoryTracker tracker || item.holdingOwner != null)
		{
			return true;
		}

		var hauled = tracker.pawn.HauledToInventoryComp();
		if (hauled == null || hauled.IsEmpty())
		{
			return true;
		}

		for (var i = 0; i < __instance.Count; i++)
		{
			var held = __instance.GetAt(i);
			if (held == item || !held.CanStackWith(item))
			{
				continue;
			}

			if (hauled.Contains(held))
			{
				canMergeWithExistingStacks = false;
				continue;
			}

			var space = Mathf.Min(item.stackCount, held.def.stackLimit - held.stackCount);
			if (space <= 0)
			{
				continue;
			}

			canMergeWithExistingStacks = false;
			var before = held.stackCount;
			held.TryAbsorbStack(item.SplitOff(space), true);
			if (held.stackCount > before)
			{
				__instance.NotifyAddedAndMergedWith(held, held.stackCount - before);
			}

			if (item.Destroyed || item.stackCount == 0)
			{
				__result = true;
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// For animal hauling
	/// </summary>
	public static IEnumerable<CodeInstruction> JobGiver_Haul_TryGiveJob_Transpiler(IEnumerable<CodeInstruction> instructions)
		=> instructions.MethodReplacer(HaulAIUtility.HaulToStorageJob, HaulToStorageJobByRace);

	public static Job HaulToStorageJobByRace(Pawn p, Thing t, bool forced) => Settings.IsAllowedRace(p.RaceProps) ? WorkGiverDefs.HaulToInventoryWorker.JobOnThing(p, t, forced) : HaulAIUtility.HaulToStorageJob(p, t, forced);

	//ITab_Pawn_Gear
	//private void DrawThingRow(ref float y, float width, Thing thing, bool inventory = false)
	public static IEnumerable<CodeInstruction> GearTabHighlightTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase method)
	{
		var texButtonDrop = AccessTools.Field(typeof(TexButton), nameof(TexButton.Drop));
		var state = 0;
		foreach (var i in instructions)
		{
			switch (state)
			{
				// TooltipHandler.TipRegion(rect2, (TipSignal) "DropThing".Translate());
				case 0 when i.LoadsConstant("DropThing"):
					state += 1;
					// GetTipForHauled(pawn,thing)
					yield return FishTranspiler.This;
					yield return FishTranspiler.CallPropertyGetter(typeof(ITab_Pawn_Gear), nameof(ITab_Pawn_Gear.SelPawnForGear));
					yield return FishTranspiler.Argument(method, "thing");
					yield return FishTranspiler.Call(GetTipForHauled);
					break;
				// Color color = flag ? Color.grey : Color.white;
				case 1 when i.LoadsField(texButtonDrop):
					state += 1;
					// GetColorForHauled(pawn,thing)
					yield return i;
					yield return FishTranspiler.This;
					yield return FishTranspiler.CallPropertyGetter(typeof(ITab_Pawn_Gear), nameof(ITab_Pawn_Gear.SelPawnForGear));
					yield return FishTranspiler.Argument(method, "thing");
					yield return FishTranspiler.Call(GetColorForHauled);
					break;
				case 2:
					state += 1;
					break;
				default:
					yield return i;
					break;
			}
		}

		if (state != 3)
		{
			Verse.Log.Warning("[PickUpAndHaul] Failed to patch ITab_Pawn_Gear.DrawThingRow. This is only used for coloring and totally harmless, but you might wanna know anyway");
		}
	}

	private static string GetTipForHauled(Pawn pawn, Thing thing)
		=> pawn.HasHauledThingInInventory(thing)
			? "PUAH.DropThing"
			: "DropThing";

	private static Color GetColorForHauled(Pawn pawn, Thing thing)
		=> pawn.HasHauledThingInInventory(thing)
		? Color.Lerp(Color.grey, Color.red, 0.5f)
		: Color.white;

	private delegate IEnumerable<CodeInstruction> OnMethodPatchCallSite(CodeInstruction instruction, MethodInfo replacementMethod, MethodBase original);


	private static IEnumerable<CodeInstruction> multiMethodReplacer(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original, string patchName, Dictionary<MethodInfo, MethodInfo> map, PropertyInfo featureFlag, OnMethodPatchCallSite OnPatchCallSite = null)
	{
		var foundMatch = false;
		foreach (var instruction in instructions)
		{
			if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
			    && instruction.operand is MethodInfo method
			    && map.TryGetValue(method, out var replacement))
			{
				foundMatch = true;

				Label skipInventoryStashCheck = default;
				if (featureFlag != null)
				{
					skipInventoryStashCheck = generator.DefineLabel();
					yield return FishTranspiler.Call(featureFlag.GetGetMethod());
					yield return FishTranspiler.IfFalse(skipInventoryStashCheck);
				}

				var doReplacement = true;
				if (OnPatchCallSite != null)
				{
					foreach (var i in OnPatchCallSite(instruction, replacement, original))
					{
						doReplacement = false;
						yield return i;
					}
				}

				if (doReplacement)
				{
					yield return FishTranspiler.Call(replacement);
				}

				if (featureFlag != null)
				{
					var doneInventoryStashCheck = generator.DefineLabel();
					yield return new CodeInstruction(OpCodes.Br_S, doneInventoryStashCheck);
					yield return instruction.WithLabels(skipInventoryStashCheck);
					yield return new CodeInstruction(OpCodes.Nop).WithLabels(doneInventoryStashCheck);
				}

				continue;
			}

			yield return instruction;
		}

		if (foundMatch)
		{
			BulkTranspilerAppliedAtOnce = true;
			Log.Message($"[PickUpAndHaul] Patched {original.DeclaringType}:{original.Name} for calling {patchName}");
		}
	}

	private static bool TryStashToInventoryOrDrop1(Pawn_CarryTracker carryTracker, IntVec3 dropLoc, ThingPlaceMode mode, out Thing resultingThing, Action<Thing, int> placedAction)
	{
		resultingThing = null;
		return !carryTracker.pawn.TryAddItemToInventoryForStashing(carryTracker.CarriedThing)
		       && carryTracker.TryDropCarriedThing(dropLoc, mode, out resultingThing, placedAction);
	}

	private static bool TryStashToInventoryOrDrop2(Pawn_CarryTracker carryTracker, IntVec3 dropLoc, int count, ThingPlaceMode mode, out Thing resultingThing, Action<Thing, int> placedAction)
	{
		resultingThing = null;
		return !carryTracker.pawn.TryAddItemToInventoryForStashing(carryTracker.CarriedThing)
		       && carryTracker.TryDropCarriedThing(dropLoc, count, mode, out resultingThing, placedAction);
	}

	private static readonly Dictionary<MethodInfo, MethodInfo> StashToInventoryOnDrop = new()
	{
		{
			AccessTools.Method(typeof(Pawn_CarryTracker), nameof(Pawn_CarryTracker.TryDropCarriedThing), [
				typeof(IntVec3), typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>),
			]),
			AccessTools.Method(typeof(HarmonyPatches), nameof(TryStashToInventoryOrDrop1))
		},
		{
			AccessTools.Method(typeof(Pawn_CarryTracker), nameof(Pawn_CarryTracker.TryDropCarriedThing), [
				typeof(IntVec3), typeof(int), typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>),
			]),
			AccessTools.Method(typeof(HarmonyPatches), nameof(TryStashToInventoryOrDrop2))
		},
	};

	private static IEnumerable<CodeInstruction> StashToInventoryOnDropTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original)
		=> multiMethodReplacer(instructions, generator, original, nameof(Pawn_CarryTracker.TryDropCarriedThing), StashToInventoryOnDrop, CurrentFeatureFlag);

	private static readonly Dictionary<MethodInfo, MethodInfo> StashInventoryOnJob = new()
	{
		{
			AccessTools.Method(typeof(GenPlace), nameof(GenPlace.TryPlaceThing), [
				typeof(Thing), typeof(IntVec3), typeof(Map), typeof(ThingPlaceMode), typeof(Action<Thing, int>), typeof(Predicate<IntVec3>), typeof(Rot4), typeof(int)
			]),
			AccessTools.Method(typeof(HarmonyPatches), nameof(GenPlace_TryPlaceThing1))
		},
		{
			AccessTools.Method(typeof(GenPlace), nameof(GenPlace.TryPlaceThing), [
				typeof(Thing), typeof(IntVec3), typeof(Map), typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>), typeof(Predicate<IntVec3>), typeof(Rot4), typeof(int)
			]),
			AccessTools.Method(typeof(HarmonyPatches), nameof(GenPlace_TryPlaceThing2))
		},
	};

	private static bool GenPlace_TryPlaceThing1(Thing thing,
		IntVec3 center,
		Map map,
		ThingPlaceMode mode,
		Action<Thing, int> placedAction,
		Predicate<IntVec3> extraValidator,
		Rot4? rot,
		int squareRadius,
		Pawn pawn // this parameter must be last to simplify IL patching
		)
	{
		if (pawn == null || pawn.IsWildMan() || !pawn.TryAddItemToInventoryForStashing(thing))
		{
			return GenPlace.TryPlaceThing(thing, center, map, mode, placedAction, extraValidator, rot, squareRadius);
		}

		return true;
	}

	private static bool GenPlace_TryPlaceThing2(
		Thing thing,
		IntVec3 center,
		Map map,
		ThingPlaceMode mode,
		out Thing lastResultingThing,
		Action<Thing, int> placedAction,
		Predicate<IntVec3> extraValidator,
		Rot4? rot,
		int squareRadius,
		Pawn pawn // this parameter must be last to simplify IL patching
		)
	{
		if (pawn == null || pawn.IsWildMan() || !pawn.TryAddItemToInventoryForStashing(thing))
		{
			return GenPlace.TryPlaceThing(thing, center, map, mode, out lastResultingThing, placedAction, extraValidator, rot, squareRadius);
		}

		// code calling this function depends on this outputing something
		lastResultingThing = thing;
		return true;
	}


	private static IEnumerable<CodeInstruction> StashOnPlacePatcher(CodeInstruction instruction, MethodInfo replacementMethod, MethodBase original)
	{
		// direct method, not an IEnumerable
		if (original.DeclaringType?.IsSubclassOf(typeof(JobDriver)) ?? false)
		{
			yield return FishTranspiler.LoadField(typeof(JobDriver), nameof(JobDriver.pawn));
			yield return FishTranspiler.Call(replacementMethod);
			yield break;
		}


		var param = original.GetParameters().FirstOrFallback(p => p.Name.ToLower() == "pawn" && p.ParameterType == typeof(Pawn));
		if (param != null)
		{
			yield return FishTranspiler.Argument(param.Position + (original.IsStatic ? 0 : 1));
			yield return FishTranspiler.Call(replacementMethod);
			yield break;
		}

		var variables = original.GetMethodBody()?.LocalVariables;
		if (variables == null || variables.Count == 0 || variables[0].LocalType != typeof(Pawn))
		{
			Verse.Log.Error($"{original.DeclaringType}:{original} method is not on a subclass of {typeof(JobDriver)} or the 1st local variable is not a {typeof(Pawn)}");
			yield return instruction;
			yield break;
		}

		yield return FishTranspiler.LoadLocal(0);
		yield return FishTranspiler.Call(replacementMethod);
	}

	private static IEnumerable<CodeInstruction> StashInventoryOnPlaceTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original)
		=> multiMethodReplacer(instructions, generator, original, nameof(GenPlace.TryPlaceThing), StashInventoryOnJob, CurrentFeatureFlag, StashOnPlacePatcher);

	private static IEnumerable<CodeInstruction> AddPendingDropsToBillCount(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		var matcher = new CodeMatcher(instructions);

		// Matches;
		//	return bill.Map.resourceCounter.GetCount(thingDefCountClass.thingDef) + GetCarriedCount(bill, thingDef);
		matcher.MatchEndForward([
			new CodeMatch(OpCodes.Ldarg_1),
			new CodeMatch(OpCodes.Callvirt),
			new CodeMatch(OpCodes.Ldfld, AccessTools.Field(typeof(Map), nameof(Map.resourceCounter))),
		]);
		if (matcher.IsInvalid)
		{
			// Using ThrowIfInvalid breaks patching for the entire method which gives false positives for other mods
			Verse.Log.Error($"[PickUpAndHaul] {original.DeclaringType}:{original.Name} - Unable to find Resource Counter call for patching bill item count - patch 1");
			return matcher.Instructions();
		}

		matcher.MatchEndForward([
			new CodeMatch(OpCodes.Add),
			new CodeMatch(OpCodes.Ret)
		]);
		
		if (matcher.IsInvalid)
		{
			// Using ThrowIfInvalid breaks patching for the entire method which gives false positives for other mods
			Verse.Log.Error($"[PickUpAndHaul] {original.DeclaringType}:{original.Name} - Unable to find entry point for patching bill item count - patch 1");
			return matcher.Instructions();
		}

		// inject;
		//	+ AddCountForPending(false, worker, bill)
		matcher.Insert([
			new CodeInstruction(OpCodes.Ldc_I4_0),
			new CodeInstruction(OpCodes.Ldarg_0),
			new CodeInstruction(OpCodes.Ldarg_1),
			new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Bill_Count), nameof(Bill_Count.AddCountForPending))),
			new CodeInstruction(OpCodes.Add)
		]);

		// Matches;
		//  if (bill.includeEquipped) { foreach ( ... bill.Map.mapPawns.FreeColonistsSpawned)
		matcher.End().MatchStartBackwards([
			new CodeMatch(OpCodes.Ldarg_1),
			new CodeMatch(OpCodes.Ldfld, AccessTools.Field(typeof(Bill_Production), nameof(Bill_Production.includeEquipped))),
			// insert code here
			new CodeMatch(OpCodes.Brfalse),
			new CodeMatch(OpCodes.Ldarg_1),
		    new CodeMatch(OpCodes.Callvirt, AccessTools.Property(typeof(Bill), nameof(Bill_Production.Map)).GetMethod)
		]);
		if (matcher.IsInvalid)
		{
			var lastError = Traverse.Create(matcher).Field<string>("lastError").Value;
			// Using ThrowIfInvalid breaks patching for the entire method which gives false positives for other mods
			Verse.Log.Error($"[PickUpAndHaul] {original.DeclaringType}:{original.Name} - Unable to find entry point for patching bill item count - patch 2\n{lastError}" );
			return matcher.Instructions();
		}

		// before the branch statement
		matcher.Advance(2);
		if (matcher.Opcode != OpCodes.Brfalse)
		{
			Verse.Log.Error($"[PickUpAndHaul] Broken transpiler in {nameof(AddPendingDropsToBillCount)}, found {matcher.Opcode}");
			return matcher.Instructions();
		}

		// inject;
		//	num2 += AddCountForPending(bill.includeEquipped, worker, bill)
		matcher.Insert(
			new CodeInstruction(OpCodes.Dup),     // bill.includeEquipped
			new CodeInstruction(OpCodes.Ldarg_0), // worker / this
			new CodeInstruction(OpCodes.Ldarg_1), // bill
			new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Bill_Count), nameof(Bill_Count.AddCountForPending))),
			new CodeInstruction(OpCodes.Ldloc_2),
			new CodeInstruction(OpCodes.Add),
			new CodeInstruction(OpCodes.Stloc_2)
		);

		Log.Message($"[PickUpAndHaul] Patched {original.DeclaringType}:{original.Name} to call {nameof(Bill_Count.AddCountForPending)}");
		return matcher.Instructions();
	}

	private static IEnumerable<CodeInstruction> AddPendingDropsToThingDefBillCount(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		var matcher = new CodeMatcher(instructions);

		// Matches;
		//	int num = 0;
		//	List<ThingDef> childThingDefs = ThingCategoryDefOf.xxx.childThingDefs;
		matcher.MatchEndForward([
			new CodeMatch(OpCodes.Ldc_I4_0),
			new CodeMatch(OpCodes.Stloc_0),
			new CodeMatch(OpCodes.Ldsfld),
			new CodeMatch(OpCodes.Ldfld, AccessTools.Field(typeof(ThingCategoryDef), nameof(ThingCategoryDef.childThingDefs))),
			new CodeMatch(OpCodes.Stloc_1),
			new CodeMatch(OpCodes.Ldc_I4_0)
		]);
		if (matcher.IsInvalid)
		{
			// Using ThrowIfInvalid breaks patching for the entire method which gives false positives for other mods
			Verse.Log.Error($"[PickUpAndHaul] Failed to patch {original.DeclaringType}:{original.Name} to call {nameof(Bill_Count.AddCountForPendingByThingDefs)}");
			return matcher.Instructions();
		}

		// inject;
		//	num = num + AddCountForPendingByThingDefs(bill, childThingDefs)
		matcher.Insert([
			new CodeInstruction(OpCodes.Ldarg_1), // bill
			new CodeInstruction(OpCodes.Ldloc_1), // childThingDefs
			new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Bill_Count), nameof(Bill_Count.AddCountForPendingByThingDefs))),
			new CodeInstruction(OpCodes.Ldloc_0),
			new CodeInstruction(OpCodes.Add),
			new CodeInstruction(OpCodes.Stloc_0)
		]);

		Log.Message($"[PickUpAndHaul] Patched {original.DeclaringType}:{original.Name} to call {nameof(Bill_Count.AddCountForPendingByThingDefs)}");
		return matcher.Instructions();
	}
}
