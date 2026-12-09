using System;
using System.Collections.Generic;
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

        for (int i = 0; i < 2500 && target.Stock[wood] < 2000; i++)
        {
            host.Game.Tick();
        }

        Assert.True(target.Stock[wood] >= 2000, "Both shipments should arrive.");
        Assert.Null(Send(host, client, build with { Sequence = 5 }));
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
