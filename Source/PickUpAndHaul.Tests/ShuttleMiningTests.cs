using DevTools.Testing;
using DevTools.Testing.DevExtensions;
using DevTools.Testing.Utils;
using RimWorld;
using RimWorld.Planet;
using System.Collections;
using Verse;
using Verse.AI;

namespace PickUpAndHaul.Tests;

[TestFixture(TestType.Playing)]
[LoadIfOdysseyActive]
public class ShuttleMiningTests
{
	private Map? homeMap;
	private Map? miningMap;
	private Site? miningSite;
	private Pawn? miner;
	private Building_PassengerShuttle? shuttle;

	[OneTimeSetUp]
	public void OneTimeSetUp()
	{
		Tweaker.SuperFast = true;
	}

	[OneTimeTearDown]
	public void OneTimeTearDown()
	{
		Tweaker.SuperFast = false;
	}

	[TearDown]
	public void TearDown()
	{
		miner?.Destroy();
		shuttle?.Destroy();

		if (miningMap != null && miningMap != homeMap && Find.Maps.Contains(miningMap))
			Current.Game.DeinitAndRemoveMap(miningMap, notifyPlayer: false);

		if (miningSite is { Destroyed: false })
			miningSite.Destroy();
		miningMap = null;
		miningSite = null;
		miner = null;
		shuttle = null;
		homeMap = null;
	}

	[Test]
	[WarningsAllowed("Passing pawn .* to world, but the TravelingTransportPod is not spawned.*", "Scatterer.*generate at")]
	public IEnumerator GoldMinedAtAWorldSiteSurvivesTheShuttleTripHome()
	{
		// Avoid resolving the Odyssey-only passenger shuttle def when running without the DLC.
		if (!ModsConfig.OdysseyActive)
		{
			Test.Skip("This shuttle regression requires the Odyssey DLC.");
			yield break;
		}

		homeMap = Find.CurrentMap;
		var homeTile = homeMap.Tile;
		var neighborTiles = new List<PlanetTile>();
		Find.WorldGrid.GetTileNeighbors(homeTile, neighborTiles);
		var siteTile = neighborTiles.FirstOrDefault(tile =>
			tile.Layer == homeTile.Layer
			&& !Find.World.Impassable(tile)
			&& !Find.WorldObjects.AnyMapParentAt(tile));
		if (!siteTile.Valid)
		{
			Test.Fail("Could not find a nearby free world tile for the gold site.");
			yield break;
		}

		miner = PawnKindDefOf.Colonist.AsBuilder()
			.WithName("Shuttle miner")
			.WithWorkMaxed(WorkTypeDefOf.Mining)
			.Spawn();

		// Odyssey's caravan-capable vehicle has its own def; ThingDefOf.Shuttle is the
		// unrelated shuttle used by other transport and quest flows.
		shuttle = (Building_PassengerShuttle)ThingMaker.MakeThing(ThingDef.Named("PassengerShuttle"));
		GenSpawn.Spawn(shuttle, homeMap.Center + new IntVec3(8, 0, 0), homeMap);
		shuttle.SetFaction(Faction.OfPlayer);
		shuttle.RefuelableComp.Refuel(shuttle.MaxFuelLevel);
		Expect.AreEqual(shuttle.MaxFuelLevel, shuttle.FuelLevel, "The test shuttle should start fully refueled.");

		// Give the outbound shuttle a real world tile and map, but keep the test mine
		// deterministic by placing its gold vein directly instead of relying on site RNG.
		miningSite = SiteMaker.MakeSite(
			SitePartDefOf.PossibleUnknownThreatMarker,
			siteTile,
			Faction.OfPlayer,
			ifHostileThenMustRemainHostile: false,
			threatPoints: 0f);
		miningSite.customLabel = "Test gold mine";
		Find.WorldObjects.Add(miningSite);
		miningMap = GetOrGenerateMapUtility.GetOrGenerateMap(siteTile, miningSite.PreferredMapSize, null);

		// Odyssey stores a passenger shuttle with the caravan on the world map. The vanilla
		// launch path then transfers the pawn into the shuttle's travelling transporter.
		miner.DeSpawn();
		shuttle.DeSpawn();
		Expect.IsTrue(miner.inventory.innerContainer.TryAdd(shuttle), "The shuttle should be carried with the colonist.");
		var outboundCaravan = CaravanMaker.MakeCaravan([miner], Faction.OfPlayer, homeTile, addToWorldPawnsIfNotAlready: false);
		var launchReport = CaravanShuttleUtility.CanLaunchCaravanShuttle(outboundCaravan);
		if (!launchReport)
		{
			Test.Fail($"The refueled shuttle could not launch to the gold site: {launchReport}");
			yield break;
		}

		CaravanShuttleUtility.LaunchShuttle(
			outboundCaravan,
			siteTile,
			new TransportersArrivalAction_LandInSpecificCell(miningSite, miningMap.Center, Rot4.North, landInShuttle: true));
		var outboundTransport = Find.WorldObjects.TravellingTransporters
			.FirstOrDefault(transport => transport.destinationTile == siteTile);
		Expect.IsNotNull(outboundTransport, "The shuttle should be travelling to the gold site.");
		Expect.IsTrue(outboundTransport!.Pawns.Contains(miner), "The colonist should be aboard the travelling shuttle.");

		yield return new WaitUntilTimeout(() => miner.Spawned && miner.Map == miningMap, GenDate.TicksPerDay);

		var goldMine = miningMap.listerThings
			.ThingsOfDef(ThingDef.Named("MineableGold"))
			.OfType<Mineable>()
			.FirstOrDefault();
		if (goldMine == null)
		{
			// This generic site has no precious-lump generation step, so place a deterministic
			// gold vein on its map rather than depending on random world-site generation.
			if (!CellFinder.TryFindRandomCell(miningMap,
					cell => cell.Standable(miningMap) && cell.GetThingList(miningMap).All(thing => thing is not Building),
					out var mineCell))
			{
				Test.Fail("Could not find a clear cell for the test gold vein.");
				yield break;
			}
			goldMine = (Mineable)GenSpawn.Spawn(ThingDef.Named("MineableGold"), mineCell, miningMap);
		}

		// Use the mineable's real yield path (the same path used when a mining job finishes),
		// so Pick Up And Haul's mining-output patch places the gold in the miner's inventory.
		goldMine.DestroyMined(miner);
		var minedGoldCount = miner.inventory.innerContainer.TotalStackCountOfDef(ThingDefOf.Gold);
		Expect.IsTrue(minedGoldCount > 0, "Mining the gold site should put gold in the colonist's inventory.");
		
		// Board using the vanilla transporter job before flying back to the already-loaded
		// home map. The final assertion accepts gold in the pawn, shuttle, or on the ground.
		// Land close to the shuttle so this boarding test does not depend on pathfinding
		// through a randomly generated 200x200 site map.
		miner.Position = CellFinder.RandomClosewalkCellNear(
			shuttle.InteractionCell,
			miningMap,
			2,
			cell => cell.GetFirstPawn(miningMap) == null);
		miner.Notify_Teleported();
		miner.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.EnterTransporter, shuttle), JobTag.Misc);
		yield return new WaitUntilTimeout(() => shuttle.TransporterComp.innerContainer.Contains(miner), GenDate.TicksPerHour);

		shuttle.RefuelableComp.Refuel(shuttle.MaxFuelLevel);
		var returnFlight = (ShipJob_FlyAway)ShipJobMaker.MakeShipJob(ShipJobDefOf.FlyAway);
		returnFlight.destinationTile = homeTile;
		returnFlight.arrivalAction = new TransportersArrivalAction_LandInSpecificCell(
			homeMap.Parent,
			homeMap.Center,
			Rot4.North,
			landInShuttle: true);
		returnFlight.dropMode = TransportShipDropMode.None;
		shuttle.ShuttleComp.shipParent.ForceJob(returnFlight);

		yield return new WaitUntilTimeout(() => miner.Spawned && miner.Map == homeMap, GenDate.TicksPerDay);

		var goldOnHomeMap = homeMap.listerThings.ThingsOfDef(ThingDefOf.Gold).Sum(thing => thing.stackCount);
		var goldInMinerInventory = miner.inventory.innerContainer.TotalStackCountOfDef(ThingDefOf.Gold);
		var goldInShuttle = shuttle.TransporterComp.innerContainer.TotalStackCountOfDef(ThingDefOf.Gold);
		Expect.AreEqual(minedGoldCount, goldOnHomeMap + goldInMinerInventory + goldInShuttle,
			"Gold mined at the world site must not be lost during shuttle return and disembarkation.");

		yield return new WaitTicks(2500);
	}
}
