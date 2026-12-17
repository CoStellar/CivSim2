using System;
using System.Collections.Generic;
using System.Linq;
using CivSim.Sim.Content;

namespace CivSim.Sim.State;

/// <summary>One good supplied by a settlement. Amounts are in hundredths of a unit.</summary>
public sealed record BuildingSupply(int From, int Good, long Amount);

/// <summary>The deliveries that can cover the shortage for an attempted building.</summary>
public sealed record BuildingSupplyPlan(int To, IReadOnlyList<BuildingSupply> Loads, int[]? Track = null, long[]? TrackPrice = null);

/// <summary>Dispatch the proposed supplies for a building. Approved is checked for live orders; replays use the recorded build target.</summary>
public sealed record SendBuildingSuppliesCommand(int Civ, int Cell, int Type, BuildingSupplyPlan? Approved = null, bool StartBuilding = false) : SimCommand(Civ);

public sealed partial class SimGame
{
    private sealed record BuildingOrder(int Civ, int Cell, int Type, int Home, RoadProject? Track);

    private readonly List<BuildingOrder> _buildingOrders = [];

    /// <summary>Construction orders waiting for access or supplies for a civilization.</summary>
    public IEnumerable<(int Cell, int Type, int Home, string Status)> PendingBuildings(int civId)
    {
        foreach (BuildingOrder order in _buildingOrders.Where(b => b.Civ == civId))
        {
            Settlement home = Settlements[order.Home];
            string status = "Waiting for materials";
            if (home.Besieged)
            {
                status = "Settlement under siege";
            }
            else if (order.Track is { Over: false } track)
            {
                status = !track.Paid && !CanAfford(home.Stock, Content.RoadLevels[0].Price, 100)
                    ? "Waiting for track materials" : $"Track: {track.Next}/{track.Cells.Count} new hexes";
            }
            yield return (order.Cell, order.Type, order.Home, status);
        }
    }

    /// <summary>Finds how to cover the missing goods from reachable settlements of the same civilization, without sending anything.</summary>
    public BuildingSupplyPlan? PlanBuildingSupplies(int civId, int cell, int typeId, bool includeTrack = true)
    {
        if (Picking || (uint)civId >= (uint)Civs.Count || Civs[civId].Dead || typeId <= 0 || typeId >= Content.Buildings.Count)
        {
            return null;
        }

        Civ civ = Civs[civId];
        BuildingType type = Content.Buildings[typeId];
        if (Array.IndexOf(type.Groups, "road") >= 0 || (uint)cell >= (uint)Geo.CellCount
            || !Knows(civ, type) || _buildingOrders.Any(b => b.Civ == civId && b.Cell == cell && b.Type == typeId))
        {
            return null;
        }

        int home = HomeOf(civ, cell);
        int[]? track = null;
        if (home < 0 && includeTrack && type.OrDeposit > 0 && OwnerAt[cell] < 0 && KnowsDeposit(civ, cell))
        {
            (home, track) = PlanMineTrack(civ, cell);
        }

        if (home < 0 || CannotPlaceBuilding(civ, cell, type, home) is not null)
        {
            return null;
        }

        Settlement to = Settlements[home];
        if (to.Besieged || HomesFull(to, type) is not null)
        {
            return null;
        }

        var missing = new long[type.Price.Length];
        long[]? trackPrice = null;
        if (track is not null)
        {
            trackPrice = new long[type.Price.Length];
            foreach (int step in track.Where(step => RoadAt[step] == 0))
            {
                for (int g = 0; g < trackPrice.Length; g++)
                {
                    trackPrice[g] += Content.RoadLevels[0].Price[g];
                }
            }
        }

        bool needsSupply = false;
        for (int g = 0; g < missing.Length; g++)
        {
            long cost = type.Price[g] + (trackPrice?[g] ?? 0);
            missing[g] = Math.Max(0, cost - to.Stock[g]);
            needsSupply |= missing[g] > 0;
            if (missing[g] > 0 && cost > to.Capacity[g])
            {
                return null;
            }
        }

        if (!needsSupply)
        {
            return track is null ? null : new BuildingSupplyPlan(home, [], track, trackPrice);
        }

        // Pending caravans (including ordinary routes) already cover part of this settlement's shortage.
        foreach (int id in civ.Units)
        {
            Unit u = Units[id];
            if (u.Job == CarrierJob.ToSettlement && u.Target == to.Id && u.Cargo is { } cargo)
            {
                for (int g = 0; g < missing.Length; g++)
                {
                    missing[g] = Math.Max(0, missing[g] - cargo[g]);
                }
            }
        }

        if (missing.All(amount => amount == 0))
        {
            return includeTrack ? new BuildingSupplyPlan(home, [], track, trackPrice) : null;
        }

        var loads = new List<BuildingSupply>();
        var path = new List<int>();
        foreach (Settlement from in civ.Settlements.Select(id => Settlements[id])
            .Where(s => s.Id != to.Id && s.Civ == civ.Id && !s.Besieged && s.People >= 2)
            .OrderBy(s => Distance(s.Center, to.Center)).ThenBy(s => s.Id))
        {
            if (!missing.Where((amount, good) => amount > 0 && from.Stock[good] > 0).Any()
                || !FindPath(NearestStore(from, to.Center), NearestStore(to, from.Center), path, civ: civ.Id))
            {
                continue;
            }

            for (int g = 0; g < missing.Length; g++)
            {
                long amount = Math.Min(missing[g], from.Stock[g]);
                if (amount > 0)
                {
                    loads.Add(new BuildingSupply(from.Id, g, amount));
                    missing[g] -= amount;
                }
            }

            if (missing.All(amount => amount == 0))
            {
                return new BuildingSupplyPlan(to.Id, loads, track, trackPrice);
            }
        }

        return null;
    }

    private string? SendBuildingSupplies(Civ civ, SendBuildingSuppliesCommand command)
    {
        BuildingSupplyPlan? plan = PlanBuildingSupplies(civ.Id, command.Cell, command.Type, includeTrack: command.StartBuilding);
        if (plan is null)
        {
            return "Supplies are no longer needed or available. Try placing the building again.";
        }

        if (command.Approved is { } approved)
        {
            var limits = approved.Loads.ToDictionary(load => (load.From, load.Good), load => load.Amount);
            if (plan.To != approved.To || !(plan.Track ?? []).SequenceEqual(approved.Track ?? [])
                || !(plan.TrackPrice ?? []).SequenceEqual(approved.TrackPrice ?? []) || plan.Loads.Any(load => load.Amount > limits.GetValueOrDefault((load.From, load.Good))))
            {
                return "The available supplies have changed. Review the updated delivery.";
            }
        }

        RoadProject? road = null;
        if (plan.Track is { } track)
        {
            if (BuildRoad(civ, track, 1, plan.To) is string refused)
            {
                return refused;
            }

            road = RoadProjects[^1];
        }

        Settlement to = Settlements[plan.To];
        foreach (var shipment in plan.Loads.GroupBy(l => l.From))
        {
            var cargo = new long[Content.Goods.Count];
            foreach (BuildingSupply load in shipment)
            {
                cargo[load.Good] = load.Amount;
            }

            DispatchSettlementCarrier(civ, Settlements[shipment.Key], to, cargo, carryFullLoad: true);
        }

        if (command.StartBuilding)
        {
            _buildingOrders.Add(new BuildingOrder(civ.Id, command.Cell, command.Type, plan.To, road));
        }

        return null;
    }

    private void ContinueBuildingOrders()
    {
        for (int i = 0; i < _buildingOrders.Count;)
        {
            BuildingOrder order = _buildingOrders[i];
            Civ civ = Civs[order.Civ];
            Settlement home = Settlements[order.Home];
            BuildingType type = Content.Buildings[order.Type];
            string? blocked = CannotPlaceBuilding(civ, order.Cell, type, order.Home);
            if (civ.Dead || home.Abandoned || home.Civ != civ.Id || (OwnerAt[order.Cell] >= 0 && OwnerAt[order.Cell] != civ.Id)
                || blocked is not null || order.Track is { Over: false } track && !RoadProjects.Contains(track))
            {
                _buildingOrders.RemoveAt(i);
                if (order.Track is { Over: false } unfinished)
                {
                    RoadProjects.Remove(unfinished);
                }

                News.Add((civ.Id, $"Order for {type.Name} cancelled: {blocked ?? "the site or settlement is no longer available."}"));
                continue;
            }

            if (order.Track is { Over: false } || home.Besieged)
            {
                i++;
                continue;
            }

            bool connected = HomeOf(civ, order.Cell) == order.Home;
            if (connected && !CanAfford(home.Stock, type.Price, 100))
            {
                if (civ.Units.Any(id => Units[id].Job == CarrierJob.ToSettlement && Units[id].Target == home.Id))
                {
                    i++;
                    continue;
                }

                blocked = $"The delivery was lost or {home.Name} no longer has the required materials. Order the building again to request supplies.";
            }

            blocked ??= connected ? Build(civ, order.Cell, order.Type) : "the site no longer belongs to the planned settlement.";
            _buildingOrders.RemoveAt(i);
            News.Add((civ.Id, blocked is null
                ? $"Construction of {type.Name} has started at {home.Name}."
                : $"Order for {type.Name} cancelled: {blocked}"));
        }
    }

    // Work out from each eligible centre, favouring existing tracks and then fewer hexes.
    private (int Settlement, int[]? Track) PlanMineTrack(Civ civ, int site)
    {
        if (Content.BuildAlongHexes <= 0 || Content.RoadLevels.Count == 0 || !civ.Known[site]
            || !civ.KnownTech[Content.RoadLevels[0].Tech])
        {
            return (-1, null);
        }

        Tables();
        int bestHome = -1;
        int[]? bestTrack = null;
        int bestCost = int.MaxValue;
        int maxSteps = Math.Min(Content.BuildAlongSearch, Content.DrawnMaxHexes - 1);
        foreach (int sid in civ.Settlements)
        {
            Settlement home = Settlements[sid];
            if (home.Abandoned || home.Besieged || Distance(home.Center, site) > Content.BuildAlongHexes)
            {
                continue;
            }

            var queue = new PriorityQueue<int, (int Cost, int Cell)>();
            var paths = new Dictionary<int, (int Cost, int Parent, int Steps)> { [home.Center] = (0, -1, 0) };
            queue.Enqueue(home.Center, (0, home.Center));
            for (int visited = 0; visited < Content.BuildAlongSearch && queue.TryDequeue(out int cell, out var priority); visited++)
            {
                var current = paths[cell];
                if (priority.Cost != current.Cost || current.Cost >= bestCost)
                {
                    continue;
                }

                if (current.Steps > 0 && Distance(cell, site) == 1 && Crossable(civ.Id, cell, DirectionTo(cell, site)))
                {
                    var route = new List<int>();
                    for (int step = cell; step != home.Center; step = paths[step].Parent)
                    {
                        route.Add(step);
                    }

                    route.Reverse();
                    bestHome = sid;
                    bestTrack = [.. route];
                    bestCost = current.Cost;
                    break;
                }

                if (current.Steps >= maxSteps)
                {
                    continue;
                }

                for (int d = 0; d < 6; d++)
                {
                    int next = _next[(cell * 6) + d];
                    if (next == site || !civ.Known[next] || OwnerAt[next] >= 0 && OwnerAt[next] != civ.Id || Cost(next, false) == 0
                        || !Crossable(civ.Id, cell, d) || WalledAgainst(civ.Id, next)
                        || Distance(home.Center, next) > Content.RoadReach)
                    {
                        continue;
                    }

                    int cost = current.Cost + 1 + (RoadAt[next] == 0 ? maxSteps + 1 : 0);
                    if (!paths.TryGetValue(next, out var old) || cost < old.Cost)
                    {
                        paths[next] = (cost, cell, current.Steps + 1);
                        queue.Enqueue(next, (cost, next));
                    }
                }
            }
        }

        return (bestHome, bestTrack);
    }
}
