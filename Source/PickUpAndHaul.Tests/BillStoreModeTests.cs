using DevTools.Testing;
using DevTools.Testing.Utils;
using RimWorld;
using System.Collections;
using Verse;

namespace PickUpAndHaul.Tests;

[TestFixture(TestType.Playing)]
public class BillStoreModeTests
{
	private Map map = null!;
	private Building_WorkTable stove = null!;
	private Pawn cook = null!;
	private Thing ingredients = null!;
	private Thing? meal;

	[OneTimeSetUp]
	public void OneTimeSetup()
	{
		Tweaker.CurTimeSpeed.SetValue(Find.TickManager, TimeSpeed.Ultrafast);
	}

	[OneTimeTearDown]
	public void OneTimeTearDown()
	{
		Tweaker.SuperFast = false;
	}

	[SetUp]
	public void Setup()
	{
		map = Find.CurrentMap;
		meal = null;

		var stoveDef = ThingDef.Named("ElectricStove");
		stove = (Building_WorkTable)ThingMaker.MakeThing(stoveDef, GenStuff.DefaultStuffFor(stoveDef));
		GenSpawn.Spawn(stove, map.Center - new IntVec3(4, 0, 0), map);
		stove.SetFaction(Faction.OfPlayer);
		stove.TryGetComp<CompPowerTrader>().PowerOn = true;

		cook = TestPawns.Worker
			.WithWorkMaxed(DefDatabase<WorkTypeDef>.GetNamed("Cooking"))
			.WithStatMultiplier(20f, StatDefOf.WorkSpeedGlobal)
			.Spawn();
		cook.skills.GetSkill(SkillDefOf.Cooking).Level = 20;

		ingredients = ThingMaker.MakeThing(ThingDef.Named("Meat_Muffalo"));
		ingredients.stackCount = 20;
		GenSpawn.Spawn(ingredients, map.Center + new IntVec3(2, 0, 0), map);
	}

	[TearDown]
	public void TearDown()
	{
		if (meal is { Spawned: true } spawnedMeal)
			spawnedMeal.Destroy();
		ingredients?.Destroy();
		stove?.Destroy();
		cook?.Destroy();
	}

	[Test]
	public IEnumerator DropOnFloorBillLeavesMealOnGround()
	{
		yield return CookOneMeal(BillStoreModeDefOf.DropOnFloor, expectInventory: false);
	}

	[Test]
	public IEnumerator StashToInventoryBillTracksMealForUnloading()
	{
		yield return CookOneMeal(BillStoreModeDefs.PUAH_StashToInventoryOption, expectInventory: true);
	}

	[Test]
	public void PendingCountOnlyIncludesTrackedMatchingThingDefs()
	{
		var bill = (Bill_Production)DefDatabase<RecipeDef>.GetNamed("CookMealSimple").MakeNewBill();
		bill.SetStoreMode(BillStoreModeDefs.PUAH_StashToInventoryOption);
		stove.BillStack.AddBill(bill);

		var granite = ThingDef.Named("BlocksGranite");
		var marble = ThingDef.Named("BlocksMarble");
		var productDefs = new List<ThingDef> { granite, marble };
		var before = Bill_Count.AddCountForPendingByThingDefs(bill, productDefs);

		AddInventoryStack(granite, 3, tracked: true);
		AddInventoryStack(marble, 5, tracked: true);
		AddInventoryStack(ThingDefOf.WoodLog, 7, tracked: true);
		AddInventoryStack(granite, 11, tracked: false);

		var added = Bill_Count.AddCountForPendingByThingDefs(bill, productDefs) - before;

		if (added != 8)
		{
			Test.Fail($"Expected 8 pending products, got {added}");
		}
	}

	private void AddInventoryStack(ThingDef def, int count, bool tracked)
	{
		var thing = ThingMaker.MakeThing(def);
		thing.stackCount = count;

		if (!cook.inventory.innerContainer.TryAdd(thing, false))
		{
			thing.Destroy();
			Test.Fail($"Could not add {count} {def.defName} to test inventory");
			return;
		}

		if (tracked)
		{
			cook.HauledToInventoryComp().RegisterHauledItem(thing);
		}
	}

	private IEnumerator CookOneMeal(BillStoreModeDef storeMode, bool expectInventory)
	{
		var mealsBeforeCooking = map.listerThings.ThingsOfDef(ThingDefOf.MealSimple).ToHashSet();
		var bill = (Bill_Production)DefDatabase<RecipeDef>.GetNamed("CookMealSimple").MakeNewBill();
		bill.SetStoreMode(storeMode);
		bill.repeatMode = BillRepeatModeDefOf.RepeatCount;
		bill.repeatCount = 1;
		stove.BillStack.AddBill(bill);

		yield return new WaitUntilTimeout(() =>
		{
			meal = cook.inventory.innerContainer
				.FirstOrDefault(thing => thing.def == ThingDefOf.MealSimple)
				   ?? map.listerThings.ThingsOfDef(ThingDefOf.MealSimple)
					   .FirstOrDefault(thing => thing.Spawned && !mealsBeforeCooking.Contains(thing));
			return meal != null;
		}, GenDate.TicksPerHour * 2);

		if (expectInventory)
		{
			var mealInInventory = cook.inventory.innerContainer
				.FirstOrDefault(thing => thing.def == ThingDefOf.MealSimple);
			if (mealInInventory == null)
			{
				Test.Fail(meal?.Spawned == true
					? "Stash to Inventory bill left the cooked meal on the ground"
					: "The cooked meal was not added to the cook's inventory");
			}
			else if (cook.HauledToInventoryComp()?.Contains(mealInInventory) != true)
			{
				Test.Fail("The cooked meal in the cook's inventory was not marked for unloading");
			}
		}
		else if (!map.listerThings.ThingsOfDef(ThingDefOf.MealSimple)
				 .Any(thing => thing.Spawned && !mealsBeforeCooking.Contains(thing)))
		{
			Test.Fail("The cooked meal was not left on the ground");
		}
	}
}
