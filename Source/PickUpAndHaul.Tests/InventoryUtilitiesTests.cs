using DevTools.Testing;
using DevTools.Testing.Utils;
using RimWorld;
using System.Reflection;
using Verse;

namespace PickUpAndHaul.Tests;

[TestFixture(TestType.Playing)]
public class InventoryUtilitiesTests
{
	[Test]
	public void StashCanMergeWhenInventoryIsAtStackLimit()
	{
		var pawn = PawnKindDefOf.Colonist.AsBuilder().Spawn();
		var existingStack = ThingMaker.MakeThing(ThingDefOf.Steel);
		var sourceStack = ThingMaker.MakeThing(ThingDefOf.Steel);
		try
		{
			existingStack.stackCount = 10;
			Expect.IsTrue(pawn.inventory.innerContainer.TryAdd(existingStack, false));
			pawn.HauledToInventoryComp().RegisterHauledItem(existingStack);

			// Use a small per-test cap to exercise the maxStacks edge case without depending
			// on another mod changing the inventory's actual capacity.
			var maxStacksField = typeof(ThingOwner).GetField("maxStacks", BindingFlags.Instance | BindingFlags.NonPublic);
			Expect.IsNotNull(maxStacksField);
			maxStacksField!.SetValue(pawn.inventory.innerContainer, 1);

			sourceStack.stackCount = 5;

			var stashed = pawn.TryAddItemToInventory(sourceStack, sourceStack.stackCount, out var remaining);

			Expect.IsTrue(stashed);
			Expect.AreEqual(1, pawn.inventory.innerContainer.Count);
			Expect.AreEqual(15, existingStack.stackCount);
			Expect.IsTrue(pawn.HauledToInventoryComp().Contains(existingStack));
		}
		finally
		{
			pawn.Destroy();
			if (existingStack is { Destroyed: false })
				existingStack.Destroy();
			if (sourceStack is { Destroyed: false })
				sourceStack.Destroy();
		}
	}

	[Test]
	public void StashDoesNotPartiallyMergeWhenTheRemainingStackCannotFit()
	{
		var pawn = PawnKindDefOf.Colonist.AsBuilder().Spawn();
		var existingStack = ThingMaker.MakeThing(ThingDefOf.Steel);
		var sourceStack = ThingMaker.MakeThing(ThingDefOf.Steel);
		try
		{
			existingStack.stackCount = existingStack.def.stackLimit - 2;
			Expect.IsTrue(pawn.inventory.innerContainer.TryAdd(existingStack, false));
			pawn.HauledToInventoryComp().RegisterHauledItem(existingStack);

			var maxStacksField = typeof(ThingOwner).GetField("maxStacks", BindingFlags.Instance | BindingFlags.NonPublic);
			Expect.IsNotNull(maxStacksField);
			maxStacksField!.SetValue(pawn.inventory.innerContainer, 1);

			sourceStack.stackCount = 5;
			var stashed = pawn.TryAddItemToInventory(sourceStack, sourceStack.stackCount, out var remaining);

			Expect.IsFalse(stashed);
			Expect.AreEqual(0, remaining);
			Expect.AreEqual(existingStack.def.stackLimit - 2, existingStack.stackCount);
			Expect.AreEqual(5, sourceStack.stackCount);
			Expect.AreEqual(1, pawn.inventory.innerContainer.Count);
		}
		finally
		{
			pawn.Destroy();
			if (existingStack is { Destroyed: false })
				existingStack.Destroy();
			if (sourceStack is { Destroyed: false })
				sourceStack.Destroy();
		}
	}
}
