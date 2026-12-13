using HarmonyLib;
using System.Diagnostics.CodeAnalysis;

namespace PickUpAndHaul;

[SuppressMessage("ReSharper", "InvertIf")]
internal class CompatHelper
{
	public static int CanFitInInventory(Pawn pawn, Thing thing)
	{
		var inventory = CombatExtendedInventory.GetComp(pawn);
		if (inventory == null || CombatExtendedInventory.CanFit == null)
		{
			return thing.stackCount; // The caller still applies the planned count and vanilla mass limit.
		}

		object[] args = [thing, 0, false, false];
		return (bool)CombatExtendedInventory.CanFit.Invoke(inventory, args) ? (int)args[1] : 0;
	}

	public static void UpdateInventory(Pawn pawn)
	{
		if (ModCompatibilityCheck.CombatExtendedIsActive)
		{
			var inventory = CombatExtendedInventory.GetComp(pawn);
			if (inventory != null)
			{
				CombatExtendedInventory.Refresh?.Invoke(inventory, null);
			}
		}

		if (ModCompatibilityCheck.NiceInventoryIsActive)
		{
			RecacheInventoryForNiceInventoryTab ??= Traverse.CreateWithType("NiceInventoryTab.ITab_Pawn_Gear_Patch").Field("shouldRecache");
			if (RecacheInventoryForNiceInventoryTab.FieldExists())
			{
				RecacheInventoryForNiceInventoryTab.SetValue(true);
			}
		}
	}

	public static Traverse RecacheInventoryForNiceInventoryTab;

	// Resolve the optional CE API only when CE is active.
	private static class CombatExtendedInventory
	{
		private static readonly Type CompType = AccessTools.TypeByName("CombatExtended.CompInventory");
		internal static readonly System.Reflection.MethodInfo CanFit = CompType == null ? null : AccessTools.Method(
			CompType, "CanFitInInventory", [typeof(Thing), typeof(int).MakeByRefType(), typeof(bool), typeof(bool)]);
		internal static readonly System.Reflection.MethodInfo Refresh = CompType == null ? null : AccessTools.Method(CompType, "UpdateInventory");

		internal static ThingComp GetComp(Pawn pawn)
			=> CompType == null ? null : pawn.AllComps.Find(CompType.IsInstanceOfType);
	}
}
