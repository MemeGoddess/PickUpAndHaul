using DevTools.Testing;
using DevTools.Testing.DevExtensions;
using DevTools.Testing.Utils;
using System.Collections;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PickUpAndHaul.Tests;

[TestFixture(TestType.Playing)]
public class CombatExtendedHarvestTests
{
	private Map map = null!;
	private Pawn hauler = null!;
	private Building_PlantGrower hydroponics = null!;
	private Zone_Stockpile? stockpile;
	private object? ceLoadout;

	[Test]
	public IEnumerator HarvestedPlantOutsideLoadoutStaysInHauledInventory()
	{
		if (!ModCompatibilityCheck.CombatExtendedIsActive)
		{
			var activeMods = string.Join(", ", ModsConfig.ActiveModsInLoadOrder.Select(mod => $"{mod.Name} ({mod.PackageId})"));
			Test.Skip($"Combat Extended is required for this regression test. Active mods: {activeMods}");
			yield break;
		}

		map = Find.CurrentMap;
		var center = map.Center;
		hauler = PawnKindDefOf.Colonist
			.AsBuilder()
			.WithName("CE harvest regression hauler")
			.WithWorkMaxed(WorkTypeDefOf.Hauling, WorkTypeDefOf.Growing)
			.WithStatMultiplier(20f, StatDefOf.WorkSpeedGlobal)
			.Spawn();

		SetUpLoadoutExcludingCotton(hauler);

		hydroponics = (Building_PlantGrower)GenSpawn.Spawn(
			ThingDefOf.HydroponicsBasin,
			center + new IntVec3(5, 0, 0),
			map);
		hydroponics.SetFaction(Faction.OfPlayer);
		hydroponics.GetComp<CompPowerTrader>().PowerOn = true;

		stockpile = map.DEV_CreateStockpileFromCells(
			GenRadial.RadialCellsAround(center - new IntVec3(5, 0, 0), 0, 4).ToArray());

		var cottonPlant = ThingDef.Named("Plant_Cotton");
		var nextPlant = ThingDef.Named("Plant_Psychoid");
		var cotton = cottonPlant.plant.harvestedThingDef;
		hydroponics.SetPlantDefToGrow(cottonPlant);
		var cells = hydroponics.OccupiedRect();
		yield return new WaitUntilTimeout(
			() => cells.Any(cell => cell.GetThingList(map).Any(thing => thing.def == cottonPlant && thing is Plant { sown: true, LifeStage: PlantLifeStage.Growing })),
			GenDate.TicksPerDay);

		foreach (var cell in cells)
		{
			if (cell.GetFirstThing<Plant>(map) is { def: var def } plant && def == cottonPlant)
				plant.Growth = 0.9f;
		}
		hydroponics.SetPlantDefToGrow(nextPlant);

		Thing? harvestedCotton = null;
		yield return new WaitUntilTimeout(() =>
		{
			harvestedCotton = hauler.inventory.innerContainer.FirstOrDefault(thing => thing.def == cotton);
			return harvestedCotton != null;
		}, GenDate.TicksPerDay);

		if (harvestedCotton == null)
		{
			Test.Fail("The cotton harvest did not reach the pawn's inventory.");
			yield break;
		}

		if (hauler.HauledToInventoryComp()?.Contains(harvestedCotton) != true)
		{
			Test.Fail("The harvested cotton was not marked as hauled inventory.");
			yield break;
		}

		var utilityLoadouts = AccessTools.TypeByName("CombatExtended.Utility_Loadouts")!;
		var isItemQuestLocked = AccessTools.Method(utilityLoadouts, "IsItemQuestLocked", [typeof(Pawn), typeof(Thing)])!;
		var questLocked = (bool)isItemQuestLocked.Invoke(null, [hauler, harvestedCotton])!;
		Expect.IsFalse(questLocked, "Pick Up and Haul tracking must not alter CE's general quest-lock check.");

		// Ask CE's drop selector directly, before any later unload job can legitimately move the harvest.
		var holdTracker = AccessTools.TypeByName("CombatExtended.Utility_HoldTracker")!;
		var getExcessThing = AccessTools.Method(holdTracker, "GetExcessThing", [
			typeof(Pawn), typeof(Thing).MakeByRefType(), typeof(int).MakeByRefType()
		])!;
		object[] dropArguments = [hauler, null!, 0];
		var hasExcessThing = (bool)getExcessThing.Invoke(null, dropArguments)!;
		if (hasExcessThing && ReferenceEquals(dropArguments[1], harvestedCotton))
		{
			Test.Fail("Combat Extended selected harvested cotton outside the loadout for dropping.");
			yield break;
		}

		// Stop further job selection after checking CE's immediate drop decision.
		hauler.jobs.StopAll();
		Expect.IsTrue(hauler.inventory.innerContainer.Contains(harvestedCotton), "The harvested cotton left the pawn's inventory during CE's drop check.");
	}

	[TearDown]
	public void TearDown()
	{
		if (hauler != null)
		{
			ResetLoadout(hauler);
			hauler.Destroy();
		}

		if (hydroponics != null)
			hydroponics.Destroy();

		foreach (var thing in stockpile?.GetSlotGroup()?.HeldThings ?? [])
			thing.Destroy();
		stockpile?.Delete();
	}

	private void SetUpLoadoutExcludingCotton(Pawn pawn)
	{
		var loadoutType = AccessTools.TypeByName("CombatExtended.Loadout")!;
		var loadoutSlotType = AccessTools.TypeByName("CombatExtended.LoadoutSlot")!;
		var loadoutManagerType = AccessTools.TypeByName("CombatExtended.LoadoutManager")!;
		var utilityLoadoutsType = AccessTools.TypeByName("CombatExtended.Utility_Loadouts")!;

		ceLoadout = Activator.CreateInstance(loadoutType, "PUAH harvest regression")!;
		AccessTools.Field(loadoutType, "dropUndefined")!.SetValue(ceLoadout, true);
		var slot = Activator.CreateInstance(loadoutSlotType, ThingDefOf.WoodLog, 1)!;
		AccessTools.Method(loadoutType, "AddSlot", [loadoutSlotType])!.Invoke(ceLoadout, [slot]);
		AccessTools.Method(loadoutManagerType, "AddLoadout", [loadoutType])!.Invoke(null, [ceLoadout]);
		AccessTools.Method(utilityLoadoutsType, "SetLoadout", [typeof(Pawn), loadoutType])!.Invoke(null, [pawn, ceLoadout]);
	}

	private void ResetLoadout(Pawn pawn)
	{
		if (ceLoadout == null)
			return;

		var loadoutManagerType = AccessTools.TypeByName("CombatExtended.LoadoutManager");
		var utilityLoadoutsType = AccessTools.TypeByName("CombatExtended.Utility_Loadouts");
		var loadoutType = AccessTools.TypeByName("CombatExtended.Loadout");
		var defaultLoadout = AccessTools.Property(loadoutManagerType, "DefaultLoadout")?.GetValue(null);
		AccessTools.Method(utilityLoadoutsType, "SetLoadout", [typeof(Pawn), loadoutType])?.Invoke(null, [pawn, defaultLoadout]);
		AccessTools.Method(loadoutManagerType, "RemoveLoadout", [loadoutType])?.Invoke(null, [ceLoadout]);
		ceLoadout = null;
	}
}
