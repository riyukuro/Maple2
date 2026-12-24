using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// Long random sequences of what a bag can be asked (moves, merges, sorts, sales, trades, mails, drops, items taken in,
// saves, logins and stops without a save), a store refused or its answer lost at random. After each step nothing is lost
// and nothing is there twice: the bag holds what the steps left in it, a login now would find the same, and what left it
// is where it went.
public class BagSequenceMySqlTests : MySqlSessionTests {
    private const long Buyer = 777001;
    private static readonly int[] Ids = [40100011, 40100012];

    private readonly Dictionary<int, int> expected = [];
    private readonly Dictionary<long, (long Owner, Item Item)> outside = [];
    // Destroyed in memory: the row is given up by the bag's next save.
    private readonly Dictionary<long, Item> destroyed = [];
    private readonly List<string> steps = [];
    private Random random = null!;

    private List<Item> Bag => session.Item.Inventory.Filter(item => Ids.Contains(item.Id)).OrderBy(item => item.Uid).ToList();

    private ConcurrentDictionary<int, FieldItem> Ground => (ConcurrentDictionary<int, FieldItem>)
        typeof(FieldManager).GetField("fieldItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Field)!;

    // The character's login, on a field.
    private void Enter() {
        test.Start().State = SessionState.Connected;
        test.EnterMap(TestGameSession.Map(2000023));
        test.TakeSent();
    }

    private bool NewItem(int amount) {
        Item? item;
        using (GameStorage.Request db = test.Storage.Context()) {
            item = db.CreateItem(test.CharacterId, new Item(Stack(Ids[random.Next(Ids.Length)]), 1, amount));
        }
        if (item == null) {
            return false;
        }
        expected[item.Id] += amount;
        return session.Item.Inventory.Add(item);
    }

    // A refusal for the next store, or none: a write, the commit, or only the commit's answer.
    private string Fault() {
        switch (random.Next(8)) {
            case 0 or 1:
                int write = random.Next(3);
                test.FailSave = _ => write-- <= 0;
                return $"writes refused from {write}";
            case 2:
                FailCommit(stored: false);
                return "commit refused";
            case 3:
                FailCommit(stored: true);
                return "answer lost";
            default:
                return "";
        }
    }

    private string Step() {
        List<Item> bag = Bag;
        Item? one = bag.Count == 0 ? null : bag[random.Next(bag.Count)];
        int kind = random.Next(13);
        if (one == null || kind == 0 && bag.Count < 12) {
            return $"new {NewItem(random.Next(1, 100))}";
        }
        int part = random.Next(3) == 0 ? one.Amount : random.Next(1, one.Amount + 1);
        switch (kind) {
            case 1 or 2 or 3:
                Item onto = bag[random.Next(bag.Count)];
                short slot = random.Next(4) == 0 ? (short) random.Next(14) : onto.Slot;
                return $"move {one.Uid} to {slot}: {session.Item.Inventory.Move(one.Uid, slot)}";
            case 4:
                session.Item.Inventory.Sort(one.Inventory, mergeStacks: random.Next(3) > 0);
                return "sort";
            case 5: { // a price of one or two stacks
                var plan = new List<(long Uid, int Amount)> { (one.Uid, part) };
                Item? second = bag.FirstOrDefault(item => item.Uid != one.Uid);
                if (second != null && random.Next(2) == 0) {
                    plan.Add((second.Uid, random.Next(1, second.Amount + 1)));
                }
                var ids = plan.Select(entry => (bag.Single(item => item.Uid == entry.Uid).Id, entry.Amount)).ToList();
                bool taken = session.Item.Inventory.ConsumeNow(plan);
                if (taken) {
                    ids.ForEach(entry => expected[entry.Id] -= entry.Amount);
                }
                return $"use {string.Join("+", plan)}: {taken}";
            }
            case 6 or 7: { // traded, mailed or listed: out of the bag first, then the new owner's in a store
                if (!session.Item.Inventory.Remove(one.Uid, out Item? sent, part, splitOwner: test.CharacterId)) {
                    return $"send {one.Uid} x{part}: stays";
                }
                bool stored = session.TrySavePurchase(db => db.SaveItems(Buyer, sent), undo: () => session.Item.TakeBackIn(sent));
                if (stored) {
                    expected[sent.Id] -= sent.Amount;
                    outside[sent.Uid] = (Buyer, sent);
                }
                return $"send {one.Uid} x{part} as {sent.Uid}: {stored}";
            }
            case 8: { // dropped on the ground
                Ground.Clear();
                new ItemInventoryHandler().Handle(session, TestGameSession.Packet(writer => {
                    writer.WriteByte(4);
                    writer.WriteLong(one.Uid);
                    writer.WriteInt(part);
                }));
                if (Ground.Values.SingleOrDefault()?.Value is not { } drop) {
                    return $"drop {one.Uid} x{part}: stays";
                }
                expected[drop.Id] -= drop.Amount;
                outside[drop.Uid] = (0, drop);
                return $"drop {one.Uid} x{part} as {drop.Uid}";
            }
            case 9: { // destroyed
                if (!session.Item.Inventory.Remove(one.Uid, out Item? gone)) {
                    return $"destroy {one.Uid}: stays";
                }
                session.Item.Inventory.Discard(gone);
                expected[gone.Id] -= gone.Amount;
                destroyed[gone.Uid] = gone;
                return $"destroy {one.Uid} x{gone.Amount}";
            }
            case 10: { // one of the others comes back
                if (outside.Count == 0) {
                    return "nothing comes back";
                }
                (long uid, (long _, Item back)) = outside.ElementAt(random.Next(outside.Count));
                int amount = back.Amount;
                bool added = session.Item.Inventory.Add(back, commit: true, returned: true);
                if (added) {
                    outside.Remove(uid);
                    expected[back.Id] += amount;
                } else {
                    back.Amount = amount;
                }
                return $"back {uid} x{amount}: {added}";
            }
            case 11:
                bool saved = SaveBag();
                return $"save: {saved}";
            default:
                return Relog(saved: random.Next(3) > 0);
        }
    }

    private bool SaveBag() {
        bool saved = session.TrySavePurchase(db => session.Item.Inventory.SaveBeside(db, new HashSet<long>()));
        if (saved) {
            destroyed.Clear();
        }
        return saved;
    }

    // The next login, after the bag's save or after a stop without one: what was destroyed since the last save is back.
    private string Relog(bool saved) {
        saved = saved && SaveBag();
        foreach (Item item in destroyed.Values) {
            expected[item.Id] += item.Amount;
        }
        destroyed.Clear();
        EndRefusals();
        Enter();
        return saved ? "login after a save" : "login after a stop";
    }

    private void EndRefusals() {
        test.FailSave = null;
        DatabaseRequest<Ms2Context>.CommitFault = null;
    }

    private void Check() {
        using var context = new Ms2Context(test.Options);
        long[] uids = [..outside.Keys];
        var rows = context.Item.AsNoTracking().Where(row => row.OwnerId == test.CharacterId && Ids.Contains(row.ItemId) || uids.Contains(row.Id))
            .Select(row => new { row.Id, row.ItemId, row.OwnerId, row.Amount }).ToList();
        var stored = rows.Where(row => row.OwnerId == test.CharacterId && !destroyed.ContainsKey(row.Id)).ToList();
        string all = string.Join("\n", steps.TakeLast(25));
        foreach (int id in Ids) {
            Assert.That((BagCount(id), stored.Where(row => row.ItemId == id).Sum(row => row.Amount)), Is.EqualTo((expected[id], expected[id])),
                $"{id}: bag, stored\n{all}");
        }
        foreach ((long uid, (long owner, Item item)) in outside) {
            var row = rows.SingleOrDefault(row => row.Id == uid);
            Assert.That((row?.OwnerId, row?.Amount), Is.EqualTo(((long?) owner, (int?) item.Amount)), $"{uid} outside\n{all}");
        }
        Assert.That(Bag.Select(item => (item.Inventory, item.Slot)), Is.Unique, all);
    }

    [Test]
    public void NothingIsLostOrDoubled([Range(1, 12)] int seed) {
        Login();
        random = new Random(seed);
        outside.Clear();
        destroyed.Clear();
        steps.Clear();
        test.Register(Ids.Select(id => Stack(id)).ToArray());
        foreach (int id in Ids) {
            expected[id] = 0;
        }
        Start();
        Enter();
        for (int i = 0; i < 6; i++) {
            NewItem(random.Next(1, 100));
        }
        for (int i = 0; i < 150; i++) {
            string fault = Fault();
            string step = Step();
            EndRefusals();
            steps.Add($"{i} {step}{(fault == "" ? "" : $" ({fault})")}");
            Check();
        }
        Assert.That(SaveBag(), Is.True);
        Check();
        var held = Bag.Select(item => (item.Uid, item.Amount, item.Slot)).ToList();
        test.Start().State = SessionState.Connected;
        Assert.That(Bag.Select(item => (item.Uid, item.Amount, item.Slot)), Is.EqualTo(held), "the next login has the same bag");
        TestContext.Out.WriteLine(string.Join("\n", steps.GroupBy(step => step.Split(' ')[1]).Select(group =>
            $"{group.Key} {group.Count()}, with a refusal {group.Count(step => step.EndsWith(')'))}")));
    }
}
