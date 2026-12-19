using CivSim.Sim.Content;

namespace CivSim.Sim.State;

/// <summary>Spend surplus food to support population growth in a settlement.</summary>
public sealed record SupportGrowthCommand(int Civ, int Settlement) : SimCommand(Civ);

public sealed partial class SimGame
{
    /// <summary>Food cost for the settlement and the condition currently preventing it from using growth support, if any.</summary>
    public (long Cost, string? Blocked) GrowthSupportQuote(Settlement settlement)
    {
        GrowthSupportRules rules = Content.GrowthSupport;
        long cost = GrowthSupportRation(settlement) * rules.CostRations;
        if (rules.DurationTicks <= 0 || rules.BonusPercent <= 0)
        {
            return (0, "Growth support is unavailable.");
        }

        string? blocked = GrowthSupportBlocked(settlement);
        if (settlement.GrowthSupportUntil <= Ticks && blocked is null
            && settlement.Stock[Content.Food] < cost + GrowthSupportReserve(settlement))
        {
            blocked = $"Keep {PriceOfFood(GrowthSupportReserve(settlement))} in reserve after paying.";
        }

        return (cost, blocked);
    }

    private string? GrowthSupportBlocked(Settlement settlement)
    {
        if (settlement.Abandoned || settlement.Besieged)
        {
            return "The settlement must be inhabited and outside siege.";
        }

        if (settlement.People <= 0 || settlement.People >= settlement.Housing)
        {
            return "The settlement needs free housing.";
        }

        if (settlement.HungryPeople > 0 || settlement.Stock[Content.Food] < GrowthSupportReserve(settlement))
        {
            return "The settlement needs a food reserve and a full ration.";
        }

        if (PopulationLossPercent(Civs[settlement.Civ], settlement) > 0)
        {
            return "The settlement is losing residents to an event.";
        }

        return null;
    }

    private long GrowthSupportReserve(Settlement settlement) => GrowthSupportRation(settlement) * Content.GrowthSupport.ReserveRations;

    private long GrowthSupportRation(Settlement settlement) => System.Math.Max(RationFood(settlement),
        settlement.People * RationPerPerson(Civs[settlement.Civ]));

    private string PriceOfFood(long amount) => $"{amount / (decimal)SimContent.One:0.##} food";

    private string? SupportGrowth(Civ civ, int id)
    {
        if ((uint)id >= (uint)Settlements.Count || Settlements[id].Civ != civ.Id)
        {
            return "Choose one of our settlements.";
        }

        Settlement settlement = Settlements[id];
        if (settlement.GrowthSupportUntil > Ticks)
        {
            return "Growth support is already active here.";
        }

        (long cost, string? blocked) = GrowthSupportQuote(settlement);
        if (blocked is not null)
        {
            return blocked;
        }

        settlement.Stock[Content.Food] -= cost;
        settlement.GrowthSupportUntil = Ticks + Content.GrowthSupport.DurationTicks;
        SyncTotals(civ);
        News.Add((civ.Id, $"Growth support has started in {settlement.Name}."));
        return null;
    }
}
