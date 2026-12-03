using System;
using System.Linq;
using CivSim.Core.Map;
using CivSim.Sim.Content;
using CivSim.Sim.State;
using Xunit;

namespace CivSim.Sim.Tests;

/// <summary>Building outside the borders beside a road from a settlement's centre (decision of 2026-12-03).</summary>
public sealed class BuildAlongRoadTests
{
    private static readonly SimContent Content = SimContent.Load();

    private static SimGame NewGame(ulong seed = 1)
    {
        SimGame g = SimGame.Create(Content, new SimSettings(seed, 66, 40, 2) { Ai = false }).Basics();
        foreach (Civ c in g.Civs)
        {
            Array.Fill(c.KnownTech, true);
            Array.Fill(c.Known, true);
            c.Era = 1;
            Settlement s = g.Settlements[c.Settlements[0]];
            Array.Fill(s.Stock, 900 * SimContent.One);
            s.People = 60;
        }

        return g;
    }

    // Lays a road from the centre (not on it) to the hex before the target.
    private static void RoadTo(SimGame g, int center, int target)
    {
        System.Collections.Generic.List<HexCoord> line = g.Geo.Line(g.Geo.FromIndex(center), g.Geo.FromIndex(target));
        for (int i = 1; i < line.Count - 1; i++)
        {
            g.RoadAt[g.Geo.Index(line[i])] = 1;
        }
    }

    // A free hex at the given distance from the centre that some building could stand on once a road leads there.
    private static (int Cell, BuildingType Type)? Spot(SimGame g, Civ civ, Settlement s, int distance)
    {
        HexCoord center = g.Geo.FromIndex(s.Center);
        for (int cell = 0; cell < g.Geo.CellCount; cell++)
        {
            if (g.OwnerAt[cell] >= 0 || g.Geo.Distance(center, g.Geo.FromIndex(cell)) != distance)
            {
                continue;
            }

            byte[] saved = [.. g.RoadAt];
            RoadTo(g, s.Center, cell);
            BuildingType? type = Content.Buildings.Skip(1).FirstOrDefault(t => t.Key != "road" && g.CannotBuild(civ, cell, t, checkPrice: false) is null);
            Array.Copy(saved, g.RoadAt, saved.Length);
            if (type is not null)
            {
                return (cell, type);
            }
        }

        return null;
    }

    [Fact]
    public void BuildingBesideARoadFromTheCentreBelongsToThatSettlement()
    {
        SimGame g = NewGame();
        Civ civ = g.Civs[0];
        Settlement s = g.Settlements[civ.Settlements[0]];
        (int cell, BuildingType type) = Spot(g, civ, s, 6) ?? throw new InvalidOperationException("no spot");

        Assert.NotNull(g.CannotBuild(civ, cell, type, checkPrice: false)); // no road yet
        Assert.Equal(-1, g.HomeOf(civ, cell));

        RoadTo(g, s.Center, cell);
        Assert.Equal(s.Id, g.HomeOf(civ, cell));
        Assert.Null(g.Apply(new BuildCommand(civ.Id, cell, type.Id)));
        Building b = g.Buildings[g.BuildingAt[cell]];
        Assert.Equal(s.Id, b.Settlement);
        Assert.Equal(civ.Id, b.Civ);
    }

    [Fact]
    public void TooFarFromTheCentreIsRefusedEvenWithARoad()
    {
        SimGame g = NewGame();
        Civ civ = g.Civs[0];
        Settlement s = g.Settlements[civ.Settlements[0]];
        int far = Content.BuildAlongHexes + 2;
        HexCoord center = g.Geo.FromIndex(s.Center);
        int cell = Enumerable.Range(0, g.Geo.CellCount)
            .First(c => g.OwnerAt[c] < 0 && g.Geo.Distance(center, g.Geo.FromIndex(c)) == far);
        RoadTo(g, s.Center, cell);
        Assert.Equal(-1, g.HomeOf(civ, cell));
    }

    [Fact]
    public void AnotherCivCannotBuildBesideOurRoad()
    {
        SimGame g = NewGame();
        Civ civ = g.Civs[0];
        Civ other = g.Civs[1];
        Settlement s = g.Settlements[civ.Settlements[0]];
        (int cell, BuildingType _) = Spot(g, civ, s, 6) ?? throw new InvalidOperationException("no spot");
        RoadTo(g, s.Center, cell);
        Assert.Equal(-1, g.HomeOf(other, cell));
    }
}
