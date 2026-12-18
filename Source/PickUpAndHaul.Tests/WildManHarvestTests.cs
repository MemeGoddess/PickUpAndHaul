using DevTools.Testing;
using DevTools.Testing.Utils;
using RimWorld;
using System.Collections;
using System.Reflection;
using Verse;

namespace PickUpAndHaul.Tests;

[TestFixture(TestType.Playing)]
public class WildManHarvestTests
{
	private Pawn wildMan;
	private Plant berryBush;
	private bool originalStashOnHarvest;
	private TimeSpeed originalTimeSpeed;

	[SetUp]
	public void SetUp()
	{
		var setting = typeof(Settings).GetField("_stashOnHarvest", BindingFlags.NonPublic | BindingFlags.Static);
		originalStashOnHarvest = (bool)setting.GetValue(null);
		setting.SetValue(null, true);
		originalTimeSpeed = (TimeSpeed)Tweaker.CurTimeSpeed.GetValue(Find.TickManager);
		Tweaker.CurTimeSpeed.SetValue(Find.TickManager, TimeSpeed.Ultrafast);
	}

	[TearDown]
	public void TearDown()
	{
		typeof(Settings).GetField("_stashOnHarvest", BindingFlags.NonPublic | BindingFlags.Static)
			.SetValue(null, originalStashOnHarvest);
		Tweaker.CurTimeSpeed.SetValue(Find.TickManager, originalTimeSpeed);
		if (wildMan is { Destroyed: false })
			wildMan.Destroy();
		if (berryBush is { Destroyed: false })
			berryBush.Destroy();
	}

	[Test]
	public IEnumerator WildManShouldEatHarvestedBerriesWithoutStashingThem()
	{
		var map = Find.CurrentMap;
		var center = map.Center;
		var rawBerries = ThingDef.Named("RawBerries");

		wildMan = PawnKindDefOf.WildMan
			.AsBuilder()
			.WithStatMultiplier(10f, StatDefOf.WorkSpeedGlobal)
			.Spawn();
		wildMan.needs.food.CurLevel = 0.05f;
		var startingFoodLevel = wildMan.needs.food.CurLevel;

		berryBush = (Plant)ThingMaker.MakeThing(ThingDef.Named("Plant_Berry"));
		GenSpawn.Spawn(berryBush, center + IntVec3.East, map);
		berryBush.Growth = 1f;

		yield return new WaitUntilTimeout(() =>
		{
			Expect.IsFalse(wildMan.inventory.innerContainer.Any(thing => thing.def == rawBerries),
				"Wild Man stashed harvested berries in their inventory");
			return wildMan.needs.food.CurLevel > startingFoodLevel + 0.1f;
		});

		Expect.IsFalse(wildMan.inventory.innerContainer.Any(thing => thing.def == rawBerries),
			"Wild Man still has harvested berries in their inventory after eating");
	}
}
