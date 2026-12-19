using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CivSim.Protocol.Messages;
using Godot;

namespace CivSim.Game.Play;

/// <summary>
/// The caravans window (Patryk, 2026-11-24: the side panel offered only the two nearest settlements and the two goods there
/// was most of, 20 at a time, and nothing could be asked for). Step by step: send from this settlement or ask for goods here;
/// the other settlement; the good, with what the giving settlement has; how much; then one caravan or a standing route.
/// The routes from and to this settlement are listed with a button to end each.
/// </summary>
public partial class PlayGame
{
    private int _carHere = -1;
    private bool _carAsk;
    private int _carOther = -1;
    private int _carGood = -1;
    private int _carAmount = 25;
    private static readonly int[] CarAmounts = [10, 25, 50, 100];

    private ConfirmationDialog? _buildingSuppliesDialog;
    private int _buildingSuppliesOfferId;

    private void ShowBuildingSupplies(BuildingSuppliesOfferMessage offer)
    {
        _buildingSuppliesOfferId = offer.Id;
        if (_buildingSuppliesDialog is null)
        {
            _buildingSuppliesDialog = new ConfirmationDialog
            {
                Title = "Construction supplies",
                Exclusive = true,
            };
            _buildingSuppliesDialog.Confirmed += () =>
            {
                _overlay?.DrawPath.Clear();
                _session?.Play(PlayCommandKind.SendBuildingSupplies, _buildingSuppliesOfferId);
            };
            _buildingSuppliesDialog.Canceled += () => _overlay?.DrawPath.Clear();
            AddChild(_buildingSuppliesDialog);
        }

        string loads = string.Join("\n", offer.Loads.GroupBy(load => load.From).Select(source =>
            source.Key + ": " + string.Join(", ", source.Select(load =>
                (load.Amount / 100m).ToString("0.##", CultureInfo.InvariantCulture) + " " + load.Good))));
        bool hasTrack = offer.Track is { Length: > 0 };
        if (_overlay is { } overlay)
        {
            overlay.DrawPath.Clear();
            if (offer.Track is { } track)
            {
                overlay.DrawColor = new Color(0.85f, 0.7f, 0.5f);
                for (int i = 0; i + 1 < track.Length; i += 2)
                {
                    overlay.DrawPath.Add((track[i], track[i + 1]));
                }
            }
        }

        _buildingSuppliesDialog.Title = hasTrack ? "Track and construction" : "Construction supplies";
        _buildingSuppliesDialog.OkButtonText = hasTrack ? "Order track and building" : "Order building";
        if (offer.Upgrade)
        {
            _buildingSuppliesDialog.Title = "Upgrade supplies";
            _buildingSuppliesDialog.OkButtonText = "Order upgrade";
        }

        string trackText = hasTrack ? $"\nTrack materials: {offer.TrackCost}" : "";
        string supplyText = loads.Length > 0 ? $"\n\nShip up to:\n{loads}" : "";
        string when = hasTrack ? "Construction starts when the track and materials are ready." : "Construction starts when the materials arrive.";
        if (offer.Upgrade)
        {
            when = "Work continues in the old building until rebuilding starts.";
            if (loads.Length == 0)
            {
                supplyText = "\n\nThe required materials are already on their way.";
            }

            if (offer.ArrivalSeconds > 0)
            {
                supplyText += $"\nEstimated delivery: {offer.ArrivalSeconds / 60}:{offer.ArrivalSeconds % 60:00} game time.";
            }
        }

        _buildingSuppliesDialog.DialogText = $"{offer.Building} for {offer.Destination}{trackText}{supplyText}\n\n{when}";
        if (!_buildingSuppliesDialog.Visible)
        {
            _buildingSuppliesDialog.PopupCentered();
        }
    }

    /// <summary>Screenshots: the caravans window of our first settlement, asking for goods.</summary>
    public void ScriptCaravans()
    {
        if (_session?.PlayView is { } v && v.Settlements.FirstOrDefault(s => s.Civ == v.Civ && s.Stock is not null) is { } home)
        {
            _selected = (home.Col, home.Row);
            OpenCaravans(home.Id, ask: true);
        }
    }

    /// <summary>Screenshots: presses "Send one caravan" in the open window.</summary>
    public void ScriptCaravanSend() => ScriptPress("Send one caravan");

    /// <summary>Screenshots and tests: presses the first button of the open window whose text starts so.</summary>
    public void ScriptPress(string start)
    {
        if (FindButton(_windowBox, start) is { } b)
        {
            b.EmitSignal(BaseButton.SignalName.Pressed);
            _uiTimer = 0;
        }
    }

    private static Button? FindButton(Node n, string text)
    {
        if (n is Button b && b.Text.StartsWith(text, StringComparison.Ordinal))
        {
            return b;
        }

        foreach (Node child in n.GetChildren())
        {
            if (FindButton(child, text) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // Opens the window for a settlement of ours; asking (true) or sending (false) first.
    private void OpenCaravans(int settlement, bool ask, int good = -1)
    {
        if (_carHere != settlement)
        {
            _carOther = -1;
        }

        _carHere = settlement;
        _carAsk = ask;
        if (good >= 0)
        {
            _carGood = good;
        }

        OpenWindow("Caravans", toggle: false);
    }

    private void CaravanWindowItems(PlayViewMessage v, PlayContentMessage c, List<UiItem> items)
    {
        PlaySettlementView? here = v.Settlements.FirstOrDefault(x => x.Id == _carHere && x.Civ == v.Civ && x.Stock is not null);
        if (here is null)
        {
            items.Add(new LineItem("Select one of our settlements first (click it on the map, or Settlements, key 1).", UiKit.Muted, 14));
            return;
        }

        var others = v.Settlements.Where(o => o.Civ == v.Civ && o.Id != here.Id && o.Stock is not null).OrderBy(o => Dist(o, here)).ToList();

        // 1. Which way.
        items.Add(new SectionItem("1. What to do"));
        items.Add(new ButtonsItem(
        [
            new ActItem($"Send goods from {here.Name}", () => { _carAsk = false; _uiTimer = 0; }, $"A caravan leaves {here.Name} with goods for another of our settlements.", Accent: _carAsk ? null : UiKit.Good),
            new ActItem($"Ask for goods in {here.Name}", () => { _carAsk = true; _uiTimer = 0; }, $"Another of our settlements sends a caravan with goods to {here.Name}.", Accent: _carAsk ? UiKit.Good : null),
        ]));

        if (others.Count == 0)
        {
            items.Add(new LineItem("We have no other settlement yet: found one with settlers to move goods between them.", UiKit.Muted, 14));
            RouteListItems(v, c, here, items);
            return;
        }

        // 2. The other settlement.
        if (_carOther < 0 || others.All(o => o.Id != _carOther))
        {
            _carOther = others[0].Id;
        }

        items.Add(new SectionItem(_carAsk ? "2. From which settlement" : "2. To which settlement"));
        items.Add(new ButtonsItem([.. others.Select(o =>
        {
            int id = o.Id;
            string tip = $"# {o.Name}\n@Distance|about {Dist(o, here)} hexes\n@People|{o.People}" + (o.Besieged ? "\nUnder siege: no caravans come or go." : "");
            return new ActItem($"{o.Name} ({Dist(o, here)} hexes)", () => { _carOther = id; _uiTimer = 0; }, tip, !o.Besieged, _carOther == id ? UiKit.Good : null);
        })]));

        PlaySettlementView other = others.First(o => o.Id == _carOther);
        PlaySettlementView from = _carAsk ? other : here;
        PlaySettlementView to = _carAsk ? here : other;
        long[] source = from.Stock!;
        long[] target = to.Stock!;

        // 3. The good: every good the giving settlement has, with how much is there and at the other end.
        items.Add(new SectionItem($"3. Which good ({from.Name} has)"));
        var goods = Enumerable.Range(0, source.Length).Where(g => source[g] >= 100).ToList();
        if (goods.Count == 0)
        {
            items.Add(new LineItem($"{from.Name} has nothing to send.", UiKit.Muted, 14));
            RouteListItems(v, c, here, items);
            return;
        }

        if (!goods.Contains(_carGood))
        {
            _carGood = goods.OrderByDescending(g => source[g]).First();
        }

        items.Add(new TilesItem([.. goods.Select(g =>
        {
            int good = g;
            PlayGoodInfo info = c.Goods[g];
            string tip = $"# {info.Name}\n@In {from.Name}|{source[g] / 100}\n@In {to.Name}|{target[g] / 100}";
            return new TileCell(info.Name, UiKit.Short(info.Name), UiKit.GoodColor(info.Key), tip, () => { _carGood = good; _uiTimer = 0; }, true,
                $"{source[g] / 100}", "goods/good_" + info.Key, good == _carGood);
        })]));

        // 4. How much.
        long have = source[_carGood] / 100;
        string goodName = c.Goods[_carGood].Name.ToLowerInvariant();
        items.Add(new SectionItem($"4. How much {goodName}"));
        var amounts = CarAmounts.Where(a => a < have).Select(a => (a, $"{a}")).ToList();
        amounts.Add(((int)Math.Min(have, 10000), $"all {have}"));
        if (!amounts.Any(x => x.Item1 == _carAmount))
        {
            _carAmount = amounts.Count > 1 ? amounts[^2].Item1 : amounts[0].Item1;
        }

        items.Add(new ButtonsItem([.. amounts.Select(x =>
        {
            int n = x.Item1;
            return new ActItem(x.Item2, () => { _carAmount = n; _uiTimer = 0; }, $"{n} {goodName} a caravan.", Accent: _carAmount == n ? UiKit.Good : null);
        })]));

        // 5. Go.
        items.Add(new SectionItem("5. Send"));
        int f = from.Id, t = to.Id, gd = _carGood, amount = _carAmount;
        items.Add(new LineItem($"{amount} {goodName}: {from.Name} → {to.Name}", UiKit.Heading, 15));
        items.Add(new ButtonsItem(
        [
            new ActItem("Send one caravan", () =>
                {
                    _session!.Play(PlayCommandKind.SendCaravan, f, gd, flag: false, b: t, c: amount);
                    Toast($"Caravan sent: {amount} {goodName}, {from.Name} → {to.Name}.", good: true); // a refusal replaces it in red
                },
                $"# One caravan\nIt takes {amount} {goodName} from {from.Name} to {to.Name} along the shortest way and comes back.\nIt walks on the map and can be raided.", !from.Besieged && !to.Besieged, UiKit.Good),
            new ActItem("Start a standing route", () =>
                {
                    _session!.Play(PlayCommandKind.Route, f, gd, _routeKeep, flag: false, b: t, c: amount, d: _routeUntil);
                    Toast($"Route set: {amount} {goodName} a trip, {from.Name} → {to.Name}. It is in the list below.", good: true);
                },
                $"# Standing route\nA caravan keeps carrying {amount} {goodName} a trip while {from.Name} keeps {_routeKeep}" + (_routeUntil > 0 ? $" and {to.Name} has fewer than {_routeUntil}." : ".") + "\nThe limits are set below.", !from.Besieged && !to.Besieged),
            new ActItem("Route along a drawn way", () => { ArmDraw(DrawMode.Route, (f, t, gd)); OpenWindow(""); },
                $"Draw over the hexes the way the caravans take from {from.Name} to {to.Name}."),
        ]));
        items.Add(RouteLimitsItem());
        RouteListItems(v, c, here, items);
    }

    private void OpenFoodSupply(int settlement)
    {
        _carHere = settlement;
        OpenWindow("Food supply", toggle: false);
    }

    private void FoodSupplyItems(PlayViewMessage v, PlayContentMessage c, List<UiItem> items)
    {
        PlaySettlementView? target = v.Settlements.FirstOrDefault(s => s.Id == _carHere && s.Civ == v.Civ && s.Stock is not null);
        int food = c.Goods.ToList().FindIndex(g => g.Key == "food");
        if (target is null || food < 0)
        {
            items.Add(new LineItem("Select one of our settlements first.", UiKit.Muted, 14));
            return;
        }

        items.Add(new SectionItem($"Supply {target.Name}"));
        items.Add(new LineItem($"Food in store: {UiKit.Num(target.Stock![food])} · Next ration: {UiKit.Num(target.RationFood)}", UiKit.Text, 14));
        PlayRouteView? active = v.Routes?.FirstOrDefault(r => r.FoodSupply && r.To == target.Id);
        if (active is not null)
        {
            string source = v.Settlements.FirstOrDefault(s => s.Id == active.From)?.Name ?? "?";
            items.Add(new LineItem($"Supplied from {source} · {active.SupplyStatus}", UiKit.Good, 14));
            items.Add(new ActItem("End food supply", () => _session?.Play(PlayCommandKind.EndRoute, active.Index),
                "A delivery already on the road still finishes its trip."));
            return;
        }

        items.Add(new LineItem("Choose a source. The route uses each settlement's current ration needs and leaves a reserve at the source.", UiKit.Muted, 14));
        foreach (PlaySettlementView source in v.Settlements.Where(s => s.Civ == v.Civ && s.Id != target.Id && s.Stock is not null)
            .OrderBy(s => Dist(s, target)).ThenBy(s => s.Id))
        {
            bool available = !target.Besieged && !source.Besieged;
            items.Add(new ActItem($"Supply from {source.Name}",
                () => _session?.Play(PlayCommandKind.FoodSupplyRoute, source.Id, b: target.Id),
                $"Food in store: {UiKit.Num(source.Stock![food])} · Next ration: {UiKit.Num(source.RationFood)} · About {Dist(source, target)} hexes"
                + (available ? "" : "\nA settlement is under siege."), available));
            items.Add(new LineItem($"In store: {UiKit.Num(source.Stock![food])} · Next ration: {UiKit.Num(source.RationFood)}", UiKit.Muted, 13));
        }
    }

    // The routes from and to this settlement, each with a button to end it.
    private void RouteListItems(PlayViewMessage v, PlayContentMessage c, PlaySettlementView here, List<UiItem> items)
    {
        var routes = (v.Routes ?? []).Where(r => r.From == here.Id || r.To == here.Id).ToList();
        items.Add(new SectionItem($"Standing routes of {here.Name} ({routes.Count})"));
        if (routes.Count == 0)
        {
            items.Add(new LineItem("None yet.", UiKit.Muted, 13));
        }

        foreach (PlayRouteView r in routes)
        {
            int index = r.Index;
            string a = v.Settlements.FirstOrDefault(x => x.Id == r.From)?.Name ?? "?";
            string b = v.Settlements.FirstOrDefault(x => x.Id == r.To)?.Name ?? "?";
            string cargo = r.FoodSupply ? "Food supply" : $"{r.Amount} {c.Goods[r.Good].Name.ToLowerInvariant()}";
            items.Add(new ActItem($"End: {cargo}: {a} → {b}" + (r.OnTheRoad ? " (on the road)" : ""),
                () => _session!.Play(PlayCommandKind.EndRoute, index), "The caravan on the road finishes its trip; no new trips.", Accent: UiKit.Warn));
        }
    }
}
