using System;
using System.Collections.Generic;
using CivSim.Core.Map;
using CivSim.Sim.Content;

namespace CivSim.Sim.State;

/// <summary>Send a caravan with goods from one of our settlements to another.</summary>
public sealed record SendCaravanCommand(int Civ, int From, int To, int Good, long Amount) : SimCommand(Civ);

/// <summary>Set up a standing route: a caravan keeps carrying the good from one settlement to the other.</summary>
/// <summary>
/// A standing route: <paramref name="Amount"/> a trip (hundredths); a trip leaves while the source keeps
/// <paramref name="KeepAtSource"/> and the target has less than <paramref name="UntilTargetHas"/> (0 = no limit; G3, 2026-11-19).
/// </summary>
public sealed record RouteCommand(int Civ, int From, int To, int Good, long Amount, int[]? Path = null, long KeepAtSource = 0, long UntilTargetHas = 0) : SimCommand(Civ);

/// <summary>Keep another settlement supplied with food according to its current ration needs.</summary>
public sealed record FoodSupplyRouteCommand(int Civ, int From, int To) : SimCommand(Civ);

/// <summary>Send porters with the materials a construction is still missing (after porters were killed on the way).</summary>
public sealed record BringMaterialsCommand(int Civ, int Building) : SimCommand(Civ);

/// <summary>Send a caravan with food from one of our settlements to an army unit of ours in the field (supply).</summary>
public sealed record SupplyUnitCommand(int Civ, int From, int Unit, long Amount) : SimCommand(Civ);

/// <summary>End a standing route (by its index in <see cref="SimGame.Routes"/>).</summary>
public sealed record EndRouteCommand(int Civ, int Route) : SimCommand(Civ);

/// <summary>
/// Goods move on the map (decision of 2026-11-17): porters carry construction materials from the nearest storehouse to the
/// site, caravans carry goods between settlements and to trade partners. Carriers are units: they walk, can be seen and can
/// be attacked. Killed carriers lose their load (decision of 2026-11-17, late evening); the owner is told and decides what next.
/// </summary>
public sealed partial class SimGame
{
    /// <summary>Standing caravan routes of every civilization.</summary>
    public List<TradeRoute> Routes { get; } = [];

    /// <summary>The storehouse of a settlement nearest to a hex, or the settlement centre when it has none.</summary>
    public int NearestStore(Settlement s, int cell)
    {
        ArgumentNullException.ThrowIfNull(s);
        int best = s.Center;
        int bestD = Geo.Distance(Geo.FromIndex(s.Center), Geo.FromIndex(cell));
        foreach (int id in Civs[s.Civ].Buildings)
        {
            Building b = Buildings[id];
            if (b.Settlement != s.Id || b.State != BuildingState.Active || Array.IndexOf(Content.Buildings[b.Type].Groups, "store") < 0)
            {
                continue;
            }

            int d = Geo.Distance(Geo.FromIndex(b.Cell), Geo.FromIndex(cell));
            if (d < bestD)
            {
                best = b.Cell;
                bestD = d;
            }
        }

        return best;
    }

    /// <summary>What a construction still lacks: its price minus what is at the site and on the way.</summary>
    public long[] Missing(Building b)
    {
        ArgumentNullException.ThrowIfNull(b);
        long[] price = Content.Buildings[b.Type].Price;
        var missing = new long[price.Length];
        for (int g = 0; g < price.Length; g++)
        {
            missing[g] = Math.Max(0, price[g] - b.Delivered[g] - b.OnTheWay[g]);
        }

        return missing;
    }

    // Takes the missing materials from the settlement's store and sends them to the site: one group of porters per good, so
    // they arrive one after another and the work can start with the first. False when the store lacks them.
    private bool SendMaterials(Building b)
    {
        Settlement s = Settlements[b.Settlement];
        long[] missing = Missing(b);
        if (!CanAfford(s.Stock, missing, 100))
        {
            return false;
        }

        int from = NearestStore(s, b.Cell);
        for (int g = 0; g < missing.Length; g++)
        {
            if (missing[g] <= 0)
            {
                continue;
            }

            var load = new long[missing.Length];
            load[g] = missing[g];
            Unit porters = NewCarrier(Civs[b.Civ], Content.Porters, s, from, load, 100);
            porters.Job = CarrierJob.ToBuilding;
            porters.Target = b.Id;
            b.OnTheWay[g] += missing[g];
            b.Porters++;
            Walk(porters, b.Cell);
        }

        return true;
    }

    private string? BringMaterials(Civ civ, int id) => WithOwn(civ, id, b =>
    {
        if (b.State is not (BuildingState.Delivery or BuildingState.Construction or BuildingState.ConstructionPaused))
        {
            return "Only a construction needs materials.";
        }

        long[] missing = Missing(b);
        if (Array.TrueForAll(missing, x => x <= 0))
        {
            return "Nothing is missing.";
        }

        if (!SendMaterials(b))
        {
            return $"{Settlements[b.Settlement].Name} lacks {CargoText(missing)}.";
        }

        SyncTotals(civ);
        return null;
    });

    // Materials reached the site: the work may go on as far as they allow.
    private void Deliver(Building b, long[] cargo)
    {
        long[] price = Content.Buildings[b.Type].Price;
        long need = 0;
        long have = 0;
        for (int g = 0; g < cargo.Length; g++)
        {
            b.OnTheWay[g] = Math.Max(0, b.OnTheWay[g] - cargo[g]);
            b.Delivered[g] = Math.Min(price[g], b.Delivered[g] + cargo[g]);
            need += price[g];
            have += b.Delivered[g];
        }

        int total = Math.Max(1, Content.Buildings[b.Type].BuildTicks);
        if (b.State == BuildingState.Construction)
        {
            b.RemainingTicks = total - WorkDone(b);
        }

        b.WorkCap = need <= 0 || have >= need ? total : (int)(total * have / need);
        if (b.State is BuildingState.Delivery or BuildingState.Construction)
        {
            Work(b);
        }
    }

    /// <summary>Ticks of building work done so far.</summary>
    public int WorkDone(Building b)
    {
        ArgumentNullException.ThrowIfNull(b);
        int total = Math.Max(1, Content.Buildings[b.Type].BuildTicks);
        return b.State == BuildingState.Construction ? (int)Math.Clamp(b.WorkCap - ((b.FinishTick - Ticks) * b.Speed / 100), 0, total) : total - b.RemainingTicks;
    }

    // Starts (or goes on with) the work up to what the materials at the site allow; otherwise waits for materials.
    private void Work(Building b)
    {
        int done = Math.Max(1, Content.Buildings[b.Type].BuildTicks) - b.RemainingTicks;
        if (done < b.WorkCap)
        {
            b.State = BuildingState.Construction;
            b.FinishTick = Ticks + Math.Max(1, (b.WorkCap - done) * 100 / Math.Max(1, b.Speed));
            Schedule(b);
        }
        else
        {
            b.State = BuildingState.Delivery;
        }
    }

    // A carrier unit leaves a settlement with goods from its store; its people stop working until they are back.
    // Goods between settlements go in caravans once the civilization has the wheel, horseback riding and the horses a caravan takes;
    // before that porters carry them (decision of 2026-11-18). The horses come back with the caravan.
    private int SettlementCarrierKind(Civ civ, Settlement home, long cargoHorses)
    {
        UnitType caravan = Content.Units[Content.Caravans];
        int horses = GoodId("horses");
        long available = horses < 0 ? 0 : home.Stock[horses] - cargoHorses;
        return Knows(civ, caravan) && (caravan.HorsesPerCaravan == 0 || available >= caravan.HorsesPerCaravan)
            ? Content.Caravans : Content.Porters;
    }

    private Unit NewCarrier(Civ civ, int kind, Settlement home, int fromCell, long[] goods, int percent, bool carryFullLoad = false)
    {
        long horses = 0;
        if (kind == Content.Caravans)
        {
            int h = GoodId("horses");
            kind = SettlementCarrierKind(civ, home, carryFullLoad && h >= 0 ? goods[h] : 0);
            if (kind == Content.Caravans)
            {
                horses = Content.Units[kind].HorsesPerCaravan;
                if (h >= 0)
                {
                    home.Stock[h] -= horses;
                }
            }
        }

        var cargo = new long[goods.Length];
        long total = 0;
        for (int g = 0; g < goods.Length; g++)
        {
            // A10 (tests 2026-11-20): the caravan's own horses leave first, so a load of horses counted before can be more than is left.
            cargo[g] = Math.Min(goods[g] * percent / 100, Math.Max(0, home.Stock[g]));
            home.Stock[g] -= cargo[g];
            total += cargo[g];
        }

        UnitType t = Content.Units[kind];
        long each = t.CargoPerPerson + (Bonus(civ, EffectKind.Cargo, t.Key, t.Groups) * SimContent.One); // baskets: Carrying
        int people = (int)Math.Clamp((total + each - 1) / Math.Max(1, each), 1, Math.Max(1, home.People - 1));
        int taken = Math.Min(people, Math.Max(0, home.People - 1));
        home.People -= taken;
        home.Idle = Math.Min(home.Idle, home.People); // B6: never more idle than people until the next count
        var u = new Unit { Id = Units.Count, Civ = civ.Id, Kind = kind, People = people, Lent = people - taken, Cell = fromCell, State = UnitState.Idle, Cargo = cargo, Home = home.Id, ReturnCell = fromCell, Horses = horses };
        Units.Add(u);
        civ.Units.Add(u.Id);
        civ.Dirty = true;
        Watch(u);
        return u;
    }

    // Starts a unit walking to a hex; arrives at once when already there. A caravan with no way there turns back with its load.
    private void Walk(Unit u, int cell)
    {
        bool way = FindPath(u.Cell, cell, u.Path, Content.Units[u.Kind].Naval, u.Civ);
        if (!way && u.Job == CarrierJob.ToUnit)
        {
            // A2 (tests 2026-11-20): no way to the unit it follows: home at once, no more searches over the whole map.
            u.Path.Clear();
            if ((uint)u.Target < (uint)Units.Count)
            {
                Units[u.Target].SupplyNoWayTick = Ticks;
            }

            GoHome(u);
            return;
        }

        if (!way && u.Job == CarrierJob.ToSettlement)
        {
            u.Path.Clear();
            u.Job = CarrierJob.Returning;
            Arrive(u);
            return;
        }

        if (!way || u.Path.Count == 0)
        {
            u.Path.Clear();
            Arrive(u);
            return;
        }

        u.PathIndex = 0;
        u.State = UnitState.Moving;
        u.NextTick = Ticks + StepTicks(u, u.Path[0]);
        ScheduleUnit(u, UnitStep);
    }

    // A carrier reached the end of its walk.
    private void Arrive(Unit u)
    {
        Civ civ = Civs[u.Civ];
        switch (u.Job)
        {
            case CarrierJob.ToBuilding:
                Building b = Buildings[u.Target];
                b.Porters = Math.Max(0, b.Porters - 1);
                if (b.Civ == u.Civ && b.State is BuildingState.Delivery or BuildingState.Construction or BuildingState.ConstructionPaused)
                {
                    Deliver(b, u.Cargo!);
                    Array.Clear(u.Cargo!);
                }

                GoHome(u); // with the load when the site is gone
                break;
            case CarrierJob.ToSettlement:
                Settlement to = Settlements[u.Target];
                long lost = Unload(to, u.Cargo!);
                string what = CargoText(u.Cargo!);
                Array.Clear(u.Cargo!);
                if (to.Civ != u.Civ)
                {
                    News.Add((to.Civ, $"A caravan of {civ.Name} delivered {what} to {to.Name}."));
                    News.Add((u.Civ, $"Our caravan delivered {what} to {to.Name} of {Civs[to.Civ].Name}."));
                }
                else if (lost > 0)
                {
                    News.Add((u.Civ, $"{to.Name} had no room for part of the caravan's load."));
                }

                GoHome(u);
                break;
            case CarrierJob.ToUnit:
                Unit army = Units[u.Target];
                if (army.State != UnitState.Gone && army.Civ == u.Civ && army.People > 0)
                {
                    if (Distance(u.Cell, army.Cell) > 1 && u.ChaseFails++ < 6)
                    {
                        Walk(u, army.Cell); // it moved: follow it
                        break;
                    }

                    if (Distance(u.Cell, army.Cell) <= 1)
                    {
                        long give = Math.Min(u.Cargo![Content.Food], Math.Max(0, ProvisionsMax(army) - army.Provisions));
                        army.Provisions += give;
                        u.Cargo[Content.Food] -= give;
                        string whom = Content.Units[army.Kind].Name.ToLowerInvariant();
                        News.Add((u.Civ, give >= SimContent.One
                            ? $"Food reached our {whom}: {give / SimContent.One} more in their packs."
                            : $"Food reached our {whom}, but their packs were already full: the caravan takes it home."));
                    }
                }

                GoHome(u);
                break;
            case CarrierJob.Returning:
                Settlement home = u.Home >= 0 && Settlements[u.Home].Civ == u.Civ ? Settlements[u.Home] : NearestOwn(civ, u.Cell) ?? Settlements[u.Home];
                home.People += Math.Max(0, u.People - u.Lent);
                if (u.Cargo is not null)
                {
                    Unload(home, u.Cargo);
                }

                if (u.Horses > 0 && GoodId("horses") is int h and >= 0)
                {
                    home.Stock[h] += u.Horses;
                }

                Gone(u);
                break;
            default:
                u.State = UnitState.Idle;
                break;
        }
    }

    private void GoHome(Unit u)
    {
        u.Job = CarrierJob.Returning;
        if (u.Route >= 0 && Routes[u.Route].Path.Count > 0)
        {
            var back = new List<int>(Routes[u.Route].Path);
            back.Reverse();
            WalkVia(u, back, u.ReturnCell);
            return;
        }

        Walk(u, u.ReturnCell);
    }

    // Walks a carrier along a drawn path, then the shortest way from its end to the destination. Falls back to the
    // shortest way when the drawing cannot be walked any more (a building on it, land changed hands…).
    private void WalkVia(Unit u, IReadOnlyList<int> drawn, int dest)
    {
        var tail = new List<int>();
        if (DrawnPath(u.Cell, drawn, false, u.Path, u.Civ) is not null || !FindPath(u.Path.Count > 0 ? u.Path[^1] : u.Cell, dest, tail, false, u.Civ))
        {
            Walk(u, dest);
            return;
        }

        u.Path.AddRange(tail);
        StartWalk(u, false);
        if (u.State == UnitState.Idle)
        {
            Arrive(u);
        }
    }

    private void Gone(Unit u)
    {
        if (u.Job == CarrierJob.ToBuilding && u.Target >= 0)
        {
            // Killed on the way: the site will not get this load. Nothing is sent again by itself.
            Building b = Buildings[u.Target];
            b.Porters = Math.Max(0, b.Porters - 1);
            for (int g = 0; g < b.OnTheWay.Length && u.Cargo is not null; g++)
            {
                b.OnTheWay[g] = Math.Max(0, b.OnTheWay[g] - u.Cargo[g]);
            }
        }

        Unwatch(u);
        u.State = UnitState.Gone;
        Civs[u.Civ].Units.Remove(u.Id);
        Civs[u.Civ].Dirty = true;
        Sink(u);
        if (u.Route >= 0 && Routes[u.Route].Caravan == u.Id)
        {
            Routes[u.Route].Caravan = -1;
        }
    }

    // Puts goods into a settlement's store up to its room; returns what did not fit (lost).
    private static long Unload(Settlement s, long[] cargo)
    {
        long lost = 0;
        for (int g = 0; g < cargo.Length; g++)
        {
            long room = Math.Max(0, s.Capacity[g] - s.Stock[g]);
            long put = Math.Min(room, cargo[g]);
            s.Stock[g] += put;
            lost += cargo[g] - put;
        }

        return lost;
    }

    /// <summary>A load as text, e.g. "20 wood, 5 stone".</summary>
    public string CargoText(long[] cargo)
    {
        ArgumentNullException.ThrowIfNull(cargo);
        var parts = new List<string>();
        for (int g = 0; g < cargo.Length; g++)
        {
            if (cargo[g] >= SimContent.One)
            {
                parts.Add($"{cargo[g] / SimContent.One} {GoodText(g)}");
            }
        }

        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }

    /// <summary>The settlement of a civilization nearest to a hex (null when it has none).</summary>
    public Settlement? NearestOwn(Civ civ, int cell)
    {
        ArgumentNullException.ThrowIfNull(civ);
        Settlement? best = null;
        int bestD = int.MaxValue;
        foreach (int sid in civ.Settlements)
        {
            int d = Geo.Distance(Geo.FromIndex(Settlements[sid].Center), Geo.FromIndex(cell));
            if (d < bestD)
            {
                best = Settlements[sid];
                bestD = d;
            }
        }

        return best;
    }

    // Carriers were killed: their load is lost, and both sides hear of it.
    private void LoseLoad(Unit carrier, int killerCiv)
    {
        if (carrier.Cargo is null)
        {
            return;
        }

        string what = CargoText(carrier.Cargo);
        Array.Clear(carrier.Cargo);
        if (what == "nothing")
        {
            return;
        }

        string kind = Content.Units[carrier.Kind].Name.ToLowerInvariant();
        string where = carrier.Job == CarrierJob.ToBuilding
            ? $" on the way to the {Content.Buildings[Buildings[carrier.Target].Type].Name.ToLowerInvariant()}; it needs the missing materials brought again"
            : "";
        News.Add((carrier.Civ, $"Our {kind} were killed by {Civs[killerCiv].Name} and {what} is lost{where}."));
        News.Add((killerCiv, $"We destroyed {Civs[carrier.Civ].Name}' {kind}; their {what} is lost."));
    }

    private readonly List<int> _wayCheck = [];

    private string? SupplyUnit(Civ civ, int from, int unit, long amount)
    {
        if ((uint)from >= (uint)Settlements.Count || Settlements[from].Civ != civ.Id || Settlements[from].Abandoned)
        {
            return "Food leaves from one of our settlements.";
        }

        if ((uint)unit >= (uint)Units.Count || Units[unit].Civ != civ.Id || Units[unit].State is UnitState.Gone or UnitState.Training || !Content.Units[Units[unit].Kind].Army)
        {
            return "Food goes to one of our army units.";
        }

        Settlement s = Settlements[from];
        if (s.Besieged)
        {
            return $"{s.Name} is under siege: no caravans come or go.";
        }

        Unit army = Units[unit];
        string whom = Content.Units[army.Kind].Name.ToLowerInvariant();
        if (ProvisionsMax(army) - army.Provisions < SimContent.One)
        {
            return $"Our {whom} have full packs."; // R2-6 (tests 2026-11-20)
        }

        foreach (int cid in civ.Units)
        {
            if (Units[cid].Job == CarrierJob.ToUnit && Units[cid].Target == unit && Units[cid].State != UnitState.Gone)
            {
                return $"A caravan with food is already on its way to our {whom}.";
            }
        }

        long send = Math.Min(amount, s.Stock[Content.Food]);
        if (send < SimContent.One)
        {
            return $"{s.Name} has no food to send.";
        }

        // A2 (tests 2026-11-20): refused at once when there is no way, instead of a caravan that searches the whole map again and again.
        int store = NearestStore(s, army.Cell);
        if (!FindPath(store, army.Cell, _wayCheck, Content.Units[Content.Caravans].Naval, civ.Id))
        {
            army.SupplyNoWayTick = Ticks;
            return $"No way to our {whom}: a river, the sea or walls are in the way.";
        }

        var load = new long[Content.Goods.Count];
        load[Content.Food] = send;
        Unit c = NewCarrier(civ, Content.Caravans, s, store, load, 100);
        c.Job = CarrierJob.ToUnit;
        c.Target = unit;
        c.ChaseFails = 0;
        Walk(c, Units[unit].Cell);
        civ.Dirty = true;
        return null;
    }

    private string? SendCaravan(Civ civ, int from, int to, int good, long amount, int route = -1)
    {
        if ((uint)from >= (uint)Settlements.Count || (uint)to >= (uint)Settlements.Count || Settlements[from].Civ != civ.Id || Settlements[to].Civ != civ.Id || from == to)
        {
            return "A caravan goes between two of our settlements.";
        }

        if ((uint)good >= (uint)Content.Goods.Count || amount <= 0)
        {
            return "Choose a good and an amount.";
        }

        Settlement s = Settlements[from];
        if (s.Besieged || Settlements[to].Besieged)
        {
            return $"{(s.Besieged ? s.Name : Settlements[to].Name)} is under siege: no caravans come or go.";
        }

        long send = Math.Min(amount, s.Stock[good]);
        if (send < SimContent.One)
        {
            return $"{s.Name} has no {GoodText(good)} to send.";
        }

        if (s.People < 2)
        {
            return $"Nobody in {s.Name} can carry it."; // abuse tests 2026-11-24: one person sent caravan after caravan
        }

        var load = new long[Content.Goods.Count];
        load[good] = send;
        DispatchSettlementCarrier(civ, s, Settlements[to], load, route);
        return null;
    }

    private void DispatchSettlementCarrier(Civ civ, Settlement from, Settlement to, long[] load, int route = -1, bool carryFullLoad = false)
    {
        Unit carrier = NewCarrier(civ, Content.Caravans, from, NearestStore(from, to.Center), load, 100, carryFullLoad);
        carrier.Job = CarrierJob.ToSettlement;
        carrier.Target = to.Id;
        carrier.Route = route;
        if (route >= 0)
        {
            Routes[route].Caravan = carrier.Id;
        }

        int dest = NearestStore(to, from.Center);
        if (route >= 0 && Routes[route].Path.Count > 0)
        {
            WalkVia(carrier, Routes[route].Path, dest);
        }
        else
        {
            Walk(carrier, dest);
        }
    }

    private string? AddRoute(Civ civ, int from, int to, int good, long amount, int[]? drawn = null, long keep = 0, long until = 0, bool foodSupply = false)
    {
        if ((uint)from >= (uint)Settlements.Count || (uint)to >= (uint)Settlements.Count || Settlements[from].Civ != civ.Id || Settlements[to].Civ != civ.Id || from == to)
        {
            return "A route goes between two of our settlements.";
        }

        if ((uint)good >= (uint)Content.Goods.Count || amount <= 0)
        {
            return "Choose a good and an amount.";
        }

        if (keep < 0 || until < 0)
        {
            return "What stays at the source and what the target should have cannot be less than nothing."; // E2 (tests 2026-11-23)
        }

        int most = civ.Settlements.Count * Content.RoutesPerSettlement;
        int have = 0;
        foreach (TradeRoute r in Routes)
        {
            have += r.Civ == civ.Id && !r.Ended ? 1 : 0;
        }

        if (have >= most)
        {
            return $"We keep at most {Content.RoutesPerSettlement} routes per settlement ({most}); end one first.";
        }

        if (foodSupply)
        {
            foreach (TradeRoute existing in Routes)
            {
                if (existing.Civ == civ.Id && existing.To == to && existing.FoodSupply && !existing.Ended)
                {
                    return "This settlement already has a food supply route. End it before choosing a new source.";
                }
            }

            Settlement source = Settlements[from];
            Settlement target = Settlements[to];
            if (source.Abandoned || target.Abandoned || source.Besieged || target.Besieged)
            {
                return "A supply route needs two inhabited settlements outside siege.";
            }

            if (!FindPath(NearestStore(source, target.Center), NearestStore(target, source.Center), _wayCheck, civ: civ.Id))
            {
                return $"No land route from {source.Name} to {target.Name}.";
            }
        }

        var route = new TradeRoute { Civ = civ.Id, From = from, To = to, Good = good, Amount = amount, KeepAtSource = Math.Max(0, keep), UntilTargetHas = Math.Max(0, until), FoodSupply = foodSupply };
        if (drawn is { Length: > 0 })
        {
            var check = new List<int>();
            string? why = DrawnPath(drawn[0], drawn, false, check, civ.Id);
            if (why is not null)
            {
                return why;
            }

            route.Path.AddRange(drawn);
        }

        Routes.Add(route);
        return null;
    }

    private string? EndRoute(Civ civ, int index)
    {
        if ((uint)index >= (uint)Routes.Count || Routes[index].Civ != civ.Id || Routes[index].Ended)
        {
            return "No such route.";
        }

        Routes[index].Ended = true;
        return null;
    }

    // Once a second per civilization: idle routes send a caravan. (Lost materials are not sent again by themselves.)
    private void LogisticsStep(Civ civ)
    {
        for (int r = 0; r < Routes.Count; r++)
        {
            TradeRoute route = Routes[r];
            if (route.Civ != civ.Id || route.Ended || route.Caravan >= 0)
            {
                continue;
            }

            if (Settlements[route.From].Civ != civ.Id || Settlements[route.To].Civ != civ.Id || Settlements[route.From].Abandoned || Settlements[route.To].Abandoned)
            {
                route.Ended = true;
                continue;
            }

            if (route.FoodSupply)
            {
                long food = FoodSupplyLoad(civ, Settlements[route.From], Settlements[route.To], out _);
                if (food >= SimContent.One)
                {
                    SendCaravan(civ, route.From, route.To, Content.Food, food, r);
                }

                continue;
            }

            // A trip leaves when at least ten units can go above what the source keeps, while the target is below its limit.
            long spare = Settlements[route.From].Stock[route.Good] - route.KeepAtSource;
            bool wanted = route.UntilTargetHas <= 0 || Settlements[route.To].Stock[route.Good] < route.UntilTargetHas;
            if (wanted && spare >= 10 * SimContent.One)
            {
                SendCaravan(civ, route.From, route.To, route.Good, Math.Min(route.Amount, spare), r);
            }
        }
    }

    /// <summary>Shows what a regular food supply route is doing or why it is waiting.</summary>
    public string FoodSupplyStatus(TradeRoute route)
    {
        if (route.Caravan >= 0)
        {
            return Units[route.Caravan].Job == CarrierJob.Returning ? "Carrier returning" : "Delivery on the road";
        }

        _ = FoodSupplyLoad(Civs[route.Civ], Settlements[route.From], Settlements[route.To], out string status);
        return status;
    }

    private long FoodSupplyLoad(Civ civ, Settlement source, Settlement target, out string status)
    {
        if (source.Besieged || target.Besieged)
        {
            status = "Waiting for the siege to end";
            return 0;
        }

        if (source.People < 2)
        {
            status = "Too few people at the source to send a carrier";
            return 0;
        }

        int food = Content.Food;
        long sourceRation = RationFood(source);
        long targetRation = RationFood(target);
        long spare = source.Stock[food] - (sourceRation * Content.Rations.SupplyReserveRations);
        long targetStock = Math.Min(target.Capacity[food], targetRation * Content.Rations.SupplyTargetRations);
        long missing = targetStock - target.Stock[food];
        if (missing < Math.Min(targetRation, targetStock) || missing < SimContent.One)
        {
            status = "Destination has enough food for now";
            return 0;
        }

        // Include ordinary caravans so the supply route does not fill the same shortfall again.
        foreach (int id in civ.Units)
        {
            Unit unit = Units[id];
            if (unit.Job == CarrierJob.ToSettlement && unit.Target == target.Id && unit.Cargo is { } cargo)
            {
                missing -= cargo[food];
            }
        }

        if (missing < SimContent.One)
        {
            status = "Food is already on the way";
            return 0;
        }

        if (spare < SimContent.One)
        {
            status = "Source is keeping food for its own rations";
            return 0;
        }

        status = "Preparing the next delivery";
        return Math.Min(spare, missing);
    }

    // A trade between two civilizations: each side's caravan carries its part to the nearest settlement of the other.
    private void TradeCaravans(Civ a, Civ b, int giveGood, long giveAmount, int wantGood, long wantAmount)
    {
        (Settlement sa, Settlement sb) = ClosestPair(a, b);
        if (!FindPath(sa.Center, sb.Center, _probe, false, a.Id) && SeaWay(a, b))
        {
            // No way on land: the goods go by trade ships between the harbours.
            ShipGoods(a, b, giveGood, giveAmount);
            ShipGoods(b, a, wantGood, wantAmount);
            string sea = $"Trade ships set out: {giveAmount / SimContent.One} {GoodText(giveGood)} of {a.Name} for {wantAmount / SimContent.One} {GoodText(wantGood)} of {b.Name}.";
            News.Add((a.Id, sea));
            News.Add((b.Id, sea));
            SyncTotals(a);
            SyncTotals(b);
            return;
        }

        var load = new long[Content.Goods.Count];
        load[giveGood] = giveAmount;
        TakeFromCiv(a, sa, giveGood, giveAmount);
        Unit ca = NewCarrier(a, Content.Caravans, sa, NearestStore(sa, sb.Center), load, 100);
        ca.Job = CarrierJob.ToSettlement;
        ca.Target = sb.Id;
        Walk(ca, NearestStore(sb, sa.Center));

        var back = new long[Content.Goods.Count];
        back[wantGood] = wantAmount;
        TakeFromCiv(b, sb, wantGood, wantAmount);
        Unit cb = NewCarrier(b, Content.Caravans, sb, NearestStore(sb, sa.Center), back, 100);
        cb.Job = CarrierJob.ToSettlement;
        cb.Target = sa.Id;
        Walk(cb, NearestStore(sa, sb.Center));
        string text = $"Caravans set out: {giveAmount / SimContent.One} {GoodText(giveGood)} of {a.Name} for {wantAmount / SimContent.One} {GoodText(wantGood)} of {b.Name}.";
        News.Add((a.Id, text));
        News.Add((b.Id, text));
        SyncTotals(a);
        SyncTotals(b);
    }

    // Gathers a good into one settlement from the civilization's others (for a trade the people agreed to as a whole).
    private void TakeFromCiv(Civ civ, Settlement into, int good, long amount)
    {
        long need = amount - into.Stock[good];
        foreach (int sid in civ.Settlements)
        {
            if (need <= 0)
            {
                break;
            }

            Settlement s = Settlements[sid];
            if (s == into)
            {
                continue;
            }

            long take = Math.Min(need, s.Stock[good]);
            s.Stock[good] -= take;
            into.Stock[good] += take;
            need -= take;
        }
    }

    private (Settlement A, Settlement B) ClosestPair(Civ a, Civ b)
    {
        Settlement bestA = Settlements[a.Settlements[0]];
        Settlement bestB = Settlements[b.Settlements[0]];
        int best = int.MaxValue;
        foreach (int i in a.Settlements)
        {
            foreach (int j in b.Settlements)
            {
                int d = Geo.Distance(Geo.FromIndex(Settlements[i].Center), Geo.FromIndex(Settlements[j].Center));
                if (d < best)
                {
                    best = d;
                    bestA = Settlements[i];
                    bestB = Settlements[j];
                }
            }
        }

        return (bestA, bestB);
    }
}
