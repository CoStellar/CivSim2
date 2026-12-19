using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CivSim.Core.Map;
using CivSim.Protocol;
using CivSim.Protocol.Messages;
using CivSim.Protocol.Transport;
using CivSim.Server;
using CivSim.Sim.Content;
using CivSim.Sim.State;
using Xunit;

namespace CivSim.Tests.Play;

public sealed class PlayBuildingSuppliesTests
{
    [Trait("Category", "Slow")]
    [Fact]
    public void BuildShortageOffersTwoSourcesAndOnlyConfirmationSendsThem()
    {
        using PlayHost host = NewHost();
        var (build, target, first, second, wood) = SetUpShortage(host.Game);
        IConnection client = Connect(host);

        BuildingSuppliesOfferMessage offer = Assert.IsType<BuildingSuppliesOfferMessage>(Send(host, client, build));
        Assert.Equal(target.Name, offer.Destination);
        Assert.Equal(new[] { 800L, 900L }, offer.Loads.Select(load => load.Amount).Order());
        Assert.Equal(new[] { first.Name, second.Name }.Order(), offer.Loads.Select(load => load.From).Order());
        Assert.Equal(800, first.Stock[wood]);
        Assert.Equal(900, second.Stock[wood]);
        Assert.Equal(300, target.Stock[wood]);
        Assert.Empty(host.Game.Units);
        Assert.Empty(host.Game.Buildings);

        target.Stock[wood] += 50; // A local delivery between the quote and confirmation reduces the amount to ship.
        var confirm = new PlayCommandMessage(2, PlayCommandKind.SendBuildingSupplies, offer.Id, 0, 0, false);
        Assert.Null(Send(host, client, confirm));
        Assert.Equal(50, first.Stock[wood] + second.Stock[wood]);
        Assert.Equal(350, target.Stock[wood]);
        Assert.Empty(host.Game.Buildings);
        Assert.Equal(1650, host.Game.Units.Sum(u => u.Cargo![wood]));
        Assert.All(host.Game.Units, u => Assert.Equal(target.Id, u.Target));

        Assert.IsType<CommandRejectedMessage>(Send(host, client, confirm with { Sequence = 3 }));
        Assert.IsType<CommandRejectedMessage>(Send(host, client, build with { Sequence = 4 }));
        Assert.Equal(2, host.Game.Units.Count);

        int site = host.Game.Geo.Index(host.Game.Geo.Wrap(build.Col, build.Row));
        for (int i = 0; i < 2500 && host.Game.BuildingAt[site] < 0; i++)
        {
            host.Game.Tick();
        }

        Assert.Equal(target.Id, Assert.Single(host.Game.Buildings, b => b.Civ == target.Civ).Settlement);
    }

    [Fact]
    public void ChangedStocksRequireReviewAndAnIncompleteShipmentNeverLeaves()
    {
        using PlayHost host = NewHost();
        var (build, target, first, second, wood) = SetUpShortage(host.Game);
        IConnection client = Connect(host);
        BuildingSuppliesOfferMessage offer = Assert.IsType<BuildingSuppliesOfferMessage>(Send(host, client, build));

        first.Stock[wood] -= 100;
        second.Stock[wood] += 100;
        var confirm = new PlayCommandMessage(2, PlayCommandKind.SendBuildingSupplies, offer.Id, 0, 0, false);
        BuildingSuppliesOfferMessage changed = Assert.IsType<BuildingSuppliesOfferMessage>(Send(host, client, confirm));
        Assert.NotEqual(offer.Id, changed.Id);
        Assert.Equal(new[] { 700L, 1000L }, changed.Loads.Select(load => load.Amount).Order());
        Assert.Empty(host.Game.Units);

        second.Stock[wood] -= 100;
        Assert.IsType<CommandRejectedMessage>(Send(host, client, confirm with { Sequence = 3, A = changed.Id }));
        Assert.IsType<CommandRejectedMessage>(Send(host, client, build with { Sequence = 4 }));
        Assert.Equal(700, first.Stock[wood]);
        Assert.Equal(900, second.Stock[wood]);
        Assert.Equal(300, target.Stock[wood]);
        Assert.Empty(host.Game.Units);
    }

    [Trait("Category", "Slow")]
    [Fact]
    public void KnownOreOutsideTheBorderCanOrderATrackAndAMineTogether()
    {
        using PlayHost host = NewHost();
        SimGame game = host.Game;
        Civ civ = game.Civs[0];
        Settlement home = game.Settlements[civ.Settlements[0]];
        BuildingType mine = game.Content.Buildings.Single(b => b.Key == "iron_mine");
        Array.Fill(civ.Known, true);
        Array.Fill(civ.KnownTech, true);
        Array.Fill(civ.RockSeen, (byte)1);
        Array.Fill(home.Stock, 100 * SimContent.One);
        civ.Era = 3;

        int site = -1;
        BuildingSupplyPlan? plan = null;
        for (int cell = 0; cell < game.Geo.CellCount && plan is null; cell++)
        {
            if (game.OwnerAt[cell] >= 0 || game.Geo.Distance(game.Geo.FromIndex(home.Center), game.Geo.FromIndex(cell)) != 4
                || game.Content.World.Biomes[game.Map.Biome[cell]].IsWater)
            {
                continue;
            }

            ushort old = game.Map.Deposit[cell];
            game.Map.Deposit.Set(cell, (ushort)mine.OrDeposit);
            plan = game.PlanBuildingSupplies(civ.Id, cell, mine.Id);
            if (plan is null)
            {
                game.Map.Deposit.Set(cell, old);
            }
            else
            {
                site = cell;
            }
        }

        Assert.NotNull(plan?.Track);
        Assert.Equal(-1, game.HomeOf(civ, site));
        HexCoord hex = game.Geo.FromIndex(site);
        IConnection client = Connect(host);
        var build = new PlayCommandMessage(1, PlayCommandKind.Build, mine.Id, hex.Col, hex.Row, false);
        BuildingSuppliesOfferMessage offer = Assert.IsType<BuildingSuppliesOfferMessage>(Send(host, client, build));
        Assert.NotEmpty(offer.Track!);
        Assert.NotEmpty(offer.TrackCost!);
        Assert.Empty(game.RoadProjects);

        Assert.Null(Send(host, client, new PlayCommandMessage(2, PlayCommandKind.SendBuildingSupplies, offer.Id, 0, 0, false)));
        RoadProject road = Assert.Single(game.RoadProjects);
        Assert.Equal(-1, game.BuildingAt[site]);
        for (int i = 0; i < 2500 && game.BuildingAt[site] < 0; i++)
        {
            game.Tick();
        }

        Assert.True(road.Over);
        Assert.All(road.Cells, cell => Assert.True(game.RoadAt[cell] > 0));
        Assert.True(game.BuildingAt[site] >= 0);
        Assert.Equal(home.Id, game.Buildings[game.BuildingAt[site]].Settlement);
    }

    [Trait("Category", "Slow")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApprovedProjectStillStartsAfterLoadingASave(bool upgrade)
    {
        string name = "pending building project " + Guid.NewGuid().ToString("N");
        string data = Path.Combine(Path.GetTempPath(), name);
        const string Scenario = "pending-construction";
        string save = PlaySaves.PathOf(name);
        try
        {
            string source = CivSim.Data.ContentLoader.DefaultDirectory;
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string copy = Path.Combine(data, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }

            string scenarios = SimScenario.Folder(data);
            Directory.CreateDirectory(scenarios);
            string people = upgrade
                ? """{ "era": "iron_age", "techs": ["masonry"], "people": 30, "stock": { "stone": 25 }, "settlements": 1, "buildings": { "hut": 1 } }"""
                : """{ "era": "neolithic", "people": 30, "stock": { "wood": 0 }, "settlements": 1 }""";
            File.WriteAllText(Path.Combine(scenarios, Scenario + ".json"), $$"""
                {
                  "name": "Construction supply replay",
                  "seed": 44,
                  "width": 28,
                  "height": 18,
                  "civilizations": 2,
                  "revealMap": true,
                  "civs": [
                    {{people}},
                    { "ai": false }
                  ]
                }
                """);
            using PlayHost host = PlayHost.Create(new PlayOptions(0) { Scenario = Scenario }, data);
            host.AutosaveOn = false;
            SimGame game = host.Game;
            Civ civ = game.Civs[0];
            Settlement home = game.Settlements[civ.Settlements[0]];
            BuildingType hut = game.Content.Buildings.Single(b => b.Key == "hut");
            Building? old = upgrade ? Assert.Single(game.Buildings, b => b.Civ == civ.Id && b.Type == hut.Id) : null;
            int cell = old?.Cell ?? home.Cells.First(i => game.CannotBuild(civ, i, hut, checkPrice: false) is null);
            HexCoord hex = game.Geo.FromIndex(cell);
            IConnection client = Connect(host);
            var build = new PlayCommandMessage(1, upgrade ? PlayCommandKind.UpgradeBuilding : PlayCommandKind.Build,
                old?.Id ?? hut.Id, hex.Col, hex.Row, false);
            BuildingSuppliesOfferMessage offer = Assert.IsType<BuildingSuppliesOfferMessage>(Send(host, client, build));
            Assert.Equal(upgrade, offer.Upgrade);
            if (old is not null)
            {
                Assert.True(offer.ArrivalSeconds > 0);
                Assert.Equal(1500, Assert.Single(offer.Loads).Amount);
                Assert.Equal("Stone", Assert.Single(offer.Loads).Good, ignoreCase: true);
                Assert.Equal(BuildingState.Active, old.State);
                Assert.Empty(game.PendingBuildings(civ.Id));
            }
            Assert.Null(Send(host, client, new PlayCommandMessage(2, PlayCommandKind.SendBuildingSupplies, offer.Id, 0, 0, false)));
            host.RunTicks(10, viewEvery: 0);
            Assert.Equal(old?.Id ?? -1, Assert.Single(game.PendingBuildings(civ.Id)).Upgrade);
            if (old is not null)
            {
                Assert.Equal(BuildingState.Active, old.State);
                while (client.TryReceive(out _))
                {
                }

                Assert.IsType<CommandRejectedMessage>(Send(host, client, build with { Sequence = 3 }));
            }

            client.Send(new SaveGameRequestMessage(name));
            host.RunTicks(0);
            Assert.True(client.TryReceive(out IProtocolMessage? saved) && saved is SaveGameResultMessage { Saved: true });

            using PlayHost loaded = PlayHost.Create(new PlayOptions(0) { LoadPath = save }, data);
            loaded.AutosaveOn = false;
            loaded.RunTicks(0);
            Assert.Equal(host.StateHash, loaded.StateHash);
            Assert.Equal(old?.Id ?? -1, Assert.Single(loaded.Game.PendingBuildings(civ.Id)).Upgrade);
            int before = old?.Id ?? -1;
            for (int i = 0; i < 2500 && loaded.Game.BuildingAt[cell] == before; i++)
            {
                loaded.RunTicks(1, viewEvery: 0);
            }

            int after = loaded.Game.BuildingAt[cell];
            Assert.True(after >= 0 && after != before);
            Assert.Equal(upgrade ? hut.UpgradesTo : hut.Id, loaded.Game.Buildings[after].Type);
            Assert.Empty(loaded.Game.PendingBuildings(civ.Id));
        }
        finally
        {
            if (Directory.Exists(data))
            {
                Directory.Delete(data, recursive: true);
            }

            File.Delete(save);
        }
    }

    private static PlayHost NewHost() => PlayHost.Create(new PlayOptions(3, 28, 18, 2) { StartPhase = false });

    private static (PlayCommandMessage Build, Settlement Target, Settlement First, Settlement Second, int Wood) SetUpShortage(SimGame game)
    {
        Civ civ = game.Civs[0];
        Settlement target = game.Settlements[civ.Settlements[0]];
        BuildingType hut = game.Content.Buildings.Single(b => b.Key == "hut");
        civ.KnownTech[hut.Tech] = true;
        int wood = game.Content.Goods.Single(g => g.Key == "wood").Id;
        int cell = target.Cells.First(i => game.CannotBuild(civ, i, hut, checkPrice: false) is null);
        HexCoord hex = game.Geo.FromIndex(cell);

        var path = new List<int>();
        Settlement AddSource(long stock)
        {
            int center = Enumerable.Range(0, game.Geo.CellCount).First(i => game.OwnerAt[i] < 0
                && game.Geo.Distance(game.Geo.FromIndex(i), game.Geo.FromIndex(target.Center)) is >= 4 and <= 8
                && game.FindPath(target.Center, i, path, civ: civ.Id));
            Settlement source = game.FoundSettlement(civ, center, 10);
            source.Stock[wood] = stock;
            return source;
        }

        target.Stock[wood] = 300;
        return (new PlayCommandMessage(1, PlayCommandKind.Build, hut.Id, hex.Col, hex.Row, false),
            target, AddSource(800), AddSource(900), wood);
    }

    private static IConnection Connect(PlayHost host)
    {
        IConnection client = host.Connect();
        client.Send(new HelloMessage(ProtocolInfo.Version, "Test"));
        host.RunTicks(0);
        while (client.TryReceive(out _))
        {
        }

        return client;
    }

    private static IProtocolMessage? Send(PlayHost host, IConnection client, PlayCommandMessage command)
    {
        client.Send(command);
        host.RunTicks(0);
        return client.TryReceive(out IProtocolMessage? message) ? message : null;
    }
}
