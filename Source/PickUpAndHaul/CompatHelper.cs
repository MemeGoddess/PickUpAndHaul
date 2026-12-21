using HarmonyLib;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

namespace PickUpAndHaul;

[SuppressMessage("ReSharper", "InvertIf")]
internal class CompatHelper
{
	private const string CECompInventoryTypeName = "CombatExtended.CompInventory";
	private static Type ceCompInventoryType;
	private static MethodInfo ceCanFitInInventory;
	private static MethodInfo ceUpdateInventory;
	private static PropertyInfo ceCurrentWeight;
	private static PropertyInfo ceCapacityWeight;
	private static PropertyInfo ceCurrentBulk;
	private static PropertyInfo ceCapacityBulk;
	private static bool missingCEApiWarningLogged;

	public static bool CeOverweight(Pawn pawn)
	{
		var ceCompInventory = GetCECompInventory(pawn);
		if (ceCompInventory == null || !TryGetCEWeightValues(ceCompInventory, out var currentWeight, out var capacityWeight, out var currentBulk, out var capacityBulk))
			return false;

		var max = Settings.MaximumOccupiedCapacityToConsiderHauling;
		return (currentWeight / capacityWeight) >= max || (currentBulk / capacityBulk) >= max;
	}

	public static int CanFitInInventory(Pawn pawn, Thing thing)
	{
		var ceCompInventory = GetCECompInventory(pawn);
		var method = CECanFitInInventory;
		if (ceCompInventory == null || method == null)
		{
			WarnMissingCEApi(nameof(CanFitInInventory));
			return thing.stackCount;
		}

		object[] arguments = [thing, 0, false, false];
		method.Invoke(ceCompInventory, arguments);
		return (int)arguments[1];
	}

	public static void UpdateInventory(Pawn pawn)
	{
		if (ModCompatibilityCheck.CombatExtendedIsActive)
		{
			var ceCompInventory = GetCECompInventory(pawn);
			if (ceCompInventory != null && CEUpdateInventory != null)
				CEUpdateInventory.Invoke(ceCompInventory, null);
			else
				WarnMissingCEApi(nameof(UpdateInventory));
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

	private static ThingComp GetCECompInventory(Pawn pawn)
	{
		if (pawn == null)
			return null;

		var compType = CECompInventoryType;
		if (compType == null)
			return null;

		return pawn.AllComps?.FirstOrDefault(compType.IsInstanceOfType);
	}

	private static bool TryGetCEWeightValues(ThingComp ceCompInventory, out float currentWeight, out float capacityWeight, out float currentBulk, out float capacityBulk)
	{
		currentWeight = 0f;
		capacityWeight = 0f;
		currentBulk = 0f;
		capacityBulk = 0f;
		if (CECurrentWeight?.GetValue(ceCompInventory) is not float cur
		    || CECapacityWeight?.GetValue(ceCompInventory) is not float cap
		    || CECurrentBulk?.GetValue(ceCompInventory) is not float curBulk
		    || CECapacityBulk?.GetValue(ceCompInventory) is not float capBulk)
		{
			WarnMissingCEApi(nameof(CeOverweight));
			return false;
		}

		currentWeight = cur;
		capacityWeight = cap;
		currentBulk = curBulk;
		capacityBulk = capBulk;
		return true;
	}

	private static void WarnMissingCEApi(string member)
	{
		if (missingCEApiWarningLogged)
			return;

		missingCEApiWarningLogged = true;
		Verse.Log.Warning($"[PickUpAndHaul] Could not access Combat Extended's CompInventory API for {member}; using the non-CE fallback");
	}

	private static Type CECompInventoryType => ceCompInventoryType ??= AccessTools.TypeByName(CECompInventoryTypeName);
	private static MethodInfo CECanFitInInventory => ceCanFitInInventory ??= AccessTools.Method(
		CECompInventoryType,
		"CanFitInInventory",
		[typeof(Thing), typeof(int).MakeByRefType(), typeof(bool), typeof(bool)]);
	private static MethodInfo CEUpdateInventory => ceUpdateInventory ??= AccessTools.Method(CECompInventoryType, "UpdateInventory", Type.EmptyTypes);
	private static PropertyInfo CECurrentWeight => ceCurrentWeight ??= AccessTools.Property(CECompInventoryType, "currentWeight");
	private static PropertyInfo CECapacityWeight => ceCapacityWeight ??= AccessTools.Property(CECompInventoryType, "capacityWeight");
	private static PropertyInfo CECurrentBulk => ceCurrentBulk ??= AccessTools.Property(CECompInventoryType, "currentBulk");
	private static PropertyInfo CECapacityBulk => ceCapacityBulk ??= AccessTools.Property(CECompInventoryType, "capacityBulk");

	public static Traverse RecacheInventoryForNiceInventoryTab;
}
