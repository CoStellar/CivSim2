namespace CivSim.Sim.State;

public sealed partial class SimGame
{
    /// <summary>Hash of the game state for determinism tests (FNV-1a over the state that matters).</summary>
    public ulong StateHash()
    {
        ulong h = 14695981039346656037UL;
        void Add(long v)
        {
            h = (h ^ (ulong)v) * 1099511628211UL;
        }

        Add(Ticks);
        long roads = 0;
        for (int i = 0; i < RoadAt.Length; i++)
        {
            roads = (roads * 31) + RoadAt[i];
        }

        Add(roads);
        HashPeace(Add);
        foreach (BuildingOrder order in _buildingOrders)
        {
            Add(order.Civ);
            Add(order.Cell);
            Add(order.Type);
            Add(order.Home);
            if (order.Track is { } track)
            {
                Add(track.Next);
                Add(track.Paid ? 1 : 0);
                Add(track.DoneTick);
                foreach (int cell in track.Cells)
                {
                    Add(cell);
                }
            }

            if (order.Upgrade >= 0)
            {
                Add(order.Upgrade);
            }

            Add(-1);
        }
        for (int i = 0; i < Routes.Count; i++)
        {
            TradeRoute route = Routes[i];
            if (route.FoodSupply && !route.Ended)
            {
                Add(i);
                Add(route.Civ);
                Add(route.From);
                Add(route.To);
                Add(route.Caravan);
                Add(-1);
            }
        }

        foreach (Civ c in Civs)
        {
            Add(c.People);
            Add(c.Hungry ? 1 : 0);
            Add(c.Era);
            Add(c.Reputation);
            Add(c.Dead ? 1 : 0);
            foreach (int k in c.KindPicks)
            {
                Add(k);
            }
            foreach (long s in c.Stock)
            {
                Add(s);
            }

            foreach (long r in c.Remainder)
            {
                Add(r);
            }

            foreach (long m in c.Made)
            {
                Add(m);
            }

            foreach (OreSign sign in c.Signs)
            {
                Add((sign.Deposit * 1_000_003L) + sign.Center);
            }
        }

        for (int i = 0; i < WorksAt.Length; i++)
        {
            if (WorksAt[i] != 0)
            {
                Add(i);
                Add(WorksAt[i]);
                Add(WallLeft[i]);
            }
        }

        foreach (Settlement s in Settlements)
        {
            Add(s.Civ);
            Add(s.Level);
            Add(s.People);
            Add(s.GrowthRemainder);
            if (s.GrowthSupportUntil > Ticks)
            {
                Add(s.GrowthSupportUntil);
            }
            Add(s.Cells.Count);
            Add(s.Gathering ? 1 : 0);
            Add(s.Guard);
            Add(s.Fighters);
            Add(s.FallenTo);
            foreach (long v in s.Stock)
            {
                Add(v);
            }
        }

        foreach (Building b in Buildings)
        {
            Add(b.Type);
            Add(b.Cell);
            Add((long)b.State);
            Add(b.FinishTick);
            Add(b.Speed);
            Add(b.WorkCap);
            Add(b.Porters);
            Add(b.Workers);
            Add(b.Starved ? 1 : 0);
        }

        foreach (Unit u in Units)
        {
            Add((long)u.State);
            Add(u.Cell);
            Add(u.People);
            Add(u.Lent);
            Add(u.Hunger);
            Add(u.SearchingSigns ? 1 : 0);
            Add(u.Weapon | (u.Armour << 8) | ((int)u.Stance << 16));
            Add(u.Wounds);
            Add(u.Provisions);
        }

        return h;
    }
}
