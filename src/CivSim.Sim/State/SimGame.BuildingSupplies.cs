using System;
using System.Collections.Generic;
using System.Linq;
using CivSim.Sim.Content;

namespace CivSim.Sim.State;

/// <summary>One good supplied by a settlement. Amounts are in hundredths of a unit.</summary>
public sealed record BuildingSupply(int From, int Good, long Amount);

/// <summary>The deliveries that can cover the shortage for an attempted building.</summary>
public sealed record BuildingSupplyPlan(int To, IReadOnlyList<BuildingSupply> Loads);

/// <summary>Dispatch the proposed supplies for a building. Approved is checked for live orders; replays use the recorded build target.</summary>
public sealed record SendBuildingSuppliesCommand(int Civ, int Cell, int Type, BuildingSupplyPlan? Approved = null) : SimCommand(Civ);

public sealed partial class SimGame
{
    /// <summary>Finds how to cover the missing goods from reachable settlements of the same civilization, without sending anything.</summary>
    public BuildingSupplyPlan? PlanBuildingSupplies(int civId, int cell, int typeId)
    {
        if (Picking || (uint)civId >= (uint)Civs.Count || Civs[civId].Dead || typeId <= 0 || typeId >= Content.Buildings.Count)
        {
            return null;
        }

        Civ civ = Civs[civId];
        BuildingType type = Content.Buildings[typeId];
        if (Array.IndexOf(type.Groups, "road") >= 0 || CannotBuild(civ, cell, type, checkPrice: false) is not null
            || CannotStartBuilding(civ, cell, type) is not null)
        {
            return null;
        }

        Settlement to = Settlements[HomeOf(civ, cell)];
        var missing = new long[type.Price.Length];
        for (int g = 0; g < missing.Length; g++)
        {
            missing[g] = Math.Max(0, type.Price[g] - to.Stock[g]);
            if (missing[g] > 0 && type.Price[g] > to.Capacity[g])
            {
                return null;
            }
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
            return null;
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
                return new BuildingSupplyPlan(to.Id, loads);
            }
        }

        return null;
    }

    private string? SendBuildingSupplies(Civ civ, SendBuildingSuppliesCommand command)
    {
        BuildingSupplyPlan? plan = PlanBuildingSupplies(civ.Id, command.Cell, command.Type);
        if (plan is null)
        {
            return "Supplies are no longer needed or available. Try placing the building again.";
        }

        if (command.Approved is { } approved)
        {
            var limits = approved.Loads.ToDictionary(load => (load.From, load.Good), load => load.Amount);
            if (plan.To != approved.To || plan.Loads.Any(load => load.Amount > limits.GetValueOrDefault((load.From, load.Good))))
            {
                return "The available supplies have changed. Review the updated delivery.";
            }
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

        return null;
    }
}
