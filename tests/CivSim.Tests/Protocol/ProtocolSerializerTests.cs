using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using CivSim.Protocol;
using CivSim.Protocol.Messages;
using CivSim.Protocol.Transport;
using Xunit;

namespace CivSim.Tests.Protocol;

public class ProtocolSerializerTests
{
    public static IEnumerable<object[]> AllMessages()
    {
        yield return [new HelloMessage(ProtocolInfo.Version, "Patryk")];
        yield return [new WelcomeMessage(ProtocolInfo.Version, 1, 2)];
        yield return [new ConnectionRejectedMessage("Full")];
        yield return [new SubmitCommandMessage(2, 7, new RenameCivilizationDto("Rome"))];
        yield return [new SubmitCommandMessage(2, 8, new MoveSettlementDto(3, 10, 12))];
        yield return [new SubmitCommandMessage(2, 9, new SplitSettlementDto(3, 14, 12, 40))];
        yield return [new CommandRejectedMessage(7, "Nope")];
        yield return [new BuildingSuppliesOfferMessage(3, "Huts", "Hill", [new BuildingSupplyLine("Ford", "Wood", 1050)], [3, 5, 3, 6], "4 wood")];
        yield return [new EndTurnMessage(12)];
        yield return [new GameViewMessage(3, 1, [new WorldView(0, "Earth", 64, 40)], [new CivilizationView(1, "Rome", true)])];
        yield return [new GameViewMessage(4, -1, [], [], 1234, SimulationSpeed.X4, [new ChronicleEntry(4, "Speed set to X4.")])];
        yield return [new HelloMessage(ProtocolInfo.Version, "Viewer", ClientRole.Observer)];
        yield return [new SetSpeedMessage(SimulationSpeed.Max)];
        yield return [new ContentMessage([new BiomeInfo(0, "deep_ocean", "Deep Ocean", true, 0x0a2647)], [new DepositInfo(1, "game", "Game", 0x8a562d)], ["None"], ["Flat"])];
        yield return [new GameViewMessage(5, 2, [], [], Settlements: [new SettlementView(0, 2, 0, 10, 12, "Camp", 0, [4000, 0, 250]), new SettlementView(3, 1, 0, 4, 4, "Other", 1, null)], Month: 3000)];
        yield return [new ContentMessage([], [], [], [], [new GoodInfo(0, "grain", "Grain", true, 0xead220)], ["Tribal Camp"])];
        yield return [new ObserverDetailsMessage(
            9,
            [new JourneyView(3, 1, 0, 10, 12, 20, 14, 80)],
            [new FieldView(0, 11, 12, 1, 60)],
            [new CellEventView(0, 5, 6, "extraction_reduction", -50, 1200)],
            [new RelationView(0, 1, RelationView.Met, 2500, -300, RelationView.Trade | RelationView.NonAggression)],
            [new ArmyView(4, 1, 2, 10, 12, 16, 12, 45, 1, 92, 80, 2, 0, 6, 8, 12)])];
        yield return [new WatchCivilizationMessage(2)];
        yield return [new FogMessage(2, 0, 9, [0, 1, 2, 2])];
        yield return [new NameSuggestionsRequestMessage(NameTarget.Settlement, 4, 1, 6)];
        yield return [new NameSuggestionsMessage(NameTarget.Civilization, 2, 0, ["Karrut", "Elawi"])];
        yield return [new SubmitCommandMessage(2, 10, new RenameSettlementDto(4, "Tarok"))];
        yield return [new CivilizationDetailsMessage(
            2, 9, "Rome", true, "Stone Age", ["Fire"], "Pottery", 40, 120, ["Aggression"], [700], ["Expansion"], [1200], ["Gatherers"], [80],
            ["Tribal Camp"], [2], 5000, 6000, ["Grain"], [12000], [new RelationDetail(1, 2, 2500, -400, RelationView.Trade, ["ActiveTrade 100%"])])];
        yield return [new GameViewMessage(6, -1, [], [new CivilizationView(1, "Rome", true) { Era = "Neolithic", People = 340, Settlements = 3, Technologies = 5 }])];
        yield return [new GameViewMessage(7, -1, [], [new CivilizationView(1, "Rome", true) { Capital = 4 }])];
        yield return [new MapChunkMessage(0, 2, 5, 32, 0, 2, 1, [2, 0], [120, 0], [-3, 0], [50, 0], [12, 0], [1, 0], [0, 0], [70, 0], [3, 0], [500, 0], [0, 0], [-1, -1], [1, 0, 2, 0, 0, 0])];
    }

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void EveryMessageRoundTrips(IProtocolMessage message)
    {
        byte[] frame = ProtocolSerializer.Serialize(message);
        IProtocolMessage back = ProtocolSerializer.Deserialize(frame);

        Assert.Equal(message.GetType(), back.GetType());

        // Records holding lists or arrays compare by reference, so compare their encoded bytes instead.
        Assert.Equal(frame, ProtocolSerializer.Serialize(back));
        if (message is GameViewMessage or ContentMessage or MapChunkMessage or ObserverDetailsMessage or FogMessage or CivilizationDetailsMessage or NameSuggestionsMessage or BuildingSuppliesOfferMessage)
        {
            return;
        }

        if (message is GameViewMessage view)
        {
            var v = (GameViewMessage)back;
            Assert.Equal(view.Turn, v.Turn);
            Assert.Equal(view.Worlds, v.Worlds);
            Assert.Equal(view.Civilizations, v.Civilizations);
        }
        else
        {
            Assert.Equal(message, back);
        }
    }

    [Fact]
    public void FrameStartsWithProtocolVersion()
    {
        byte[] frame = ProtocolSerializer.Serialize(new EndTurnMessage(1));
        Assert.Equal(ProtocolInfo.Version, BinaryPrimitives.ReadInt32LittleEndian(frame));
    }

    [Fact]
    public void WrongVersionIsRejected()
    {
        byte[] frame = ProtocolSerializer.Serialize(new EndTurnMessage(1));
        BinaryPrimitives.WriteInt32LittleEndian(frame, ProtocolInfo.Version + 1);
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.Deserialize(frame));
    }

    [Fact]
    public void GarbageIsRejected()
    {
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.Deserialize(new byte[] { 1, 0 }));
        byte[] bad = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(bad, ProtocolInfo.Version);
        bad[4] = 0xC1; // never-used MessagePack byte
        Assert.Throws<ProtocolException>(() => ProtocolSerializer.Deserialize(bad));
    }

    [Fact]
    public void WireFormatIsStable()
    {
        // Compatibility guard: version 3 frames must keep encoding the same way.
        // Version 2 added the client role to Hello (observer mode) and the map, content and speed messages.
        // Version 3 added settlements and game time to the view and goods and settlement levels to the content.
        // Version 4 added wild food and influence strength to map chunks.
        // Version 5 added settlement status and claims, the died-out month and the settlement asset commands.
        // Version 6 added seasons and the growing season to map chunks (globe, stage 1b).
        // Version 7 added the live season (temperature and growth of the current turn) to map chunks and the view.
        // Version 8 added the observer layers (journeys, fields, events, relations), the followed civilization (fog and
        // details) and era, people, settlements and technologies of each civilization for observers (stage 5),
        // and renaming settlements with name suggestions from the peoples' languages (GDD 5.6).
        // Version 9 added war campaigns (armies and their carriers) to the observer layers (stage 4e PR 3).
        // Version 10 added the title and the government of each civilization for observers (stage 4f).
        // Version 11 added the leader of the followed civilization (stage 4f PR 2).
        // Version 14: live speeds x1/x2/x4 (ADR 0025; x4 replaced x5).
        // Version 15: units in the view and the unit commands (stage 6 PR 3a).
        // Version 16: the role of a unit in the view and the army commands (stage 6 PR 3b).
        // Version 17: area tasks: StartTaskDto, the task of work groups in UnitView, task kinds in the content (stage 6 PR 4a).
        // Version 18: levers of the helmsman (SetLeverDto, the player's levers and the AI's decisions in the view) and the civilization
        // a player asks for in Hello (stage 6 PR P, ADR 0027). Hello has four fields now.
        // Version 20: settlement looks and the settlers' food in the view (stage 6 PR P2b).
        // Version 22: the new game (ADR 0028). Versions 23 to 26: alerts, fog with memory, the Stone Age rebuild.
        // Version 27: rations of the settlements and their units. Version 28: building upgrades and patrols to resume. Version 29: branches of the technology tree. Version 30: test scenarios. Version 31: surveys of the ground.
        // Version 45: Hello has seven fields (game version, password, return key; multiplayer MP2).
        byte[] frame = ProtocolSerializer.Serialize(new HelloMessage(1, "A", GameVersion: "V"));
        Assert.Equal("36000000" + "920097" + "01A14100FF" + "A156" + "A0" + "A0", Convert.ToHexString(frame));
    }

    [Fact]
    public void InMemoryConnectionDeliversBothWaysInOrder()
    {
        (InMemoryConnection client, InMemoryConnection server) = InMemoryConnection.CreatePair();
        client.Send(new EndTurnMessage(1));
        client.Send(new EndTurnMessage(2));
        server.Send(new ConnectionRejectedMessage("x"));

        Assert.True(server.TryReceive(out IProtocolMessage? a));
        Assert.True(server.TryReceive(out IProtocolMessage? b));
        Assert.False(server.TryReceive(out _));
        Assert.Equal(new EndTurnMessage(1), a);
        Assert.Equal(new EndTurnMessage(2), b);
        Assert.True(client.TryReceive(out IProtocolMessage? c));
        Assert.IsType<ConnectionRejectedMessage>(c);

        client.Close();
        Assert.False(server.IsOpen);
        Assert.Throws<InvalidOperationException>(() => server.Send(new EndTurnMessage(3)));
    }
}
