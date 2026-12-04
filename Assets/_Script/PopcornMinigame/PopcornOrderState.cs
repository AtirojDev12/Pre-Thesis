using System;
using UnityEngine;

/// <summary>One atomic snapshot: partial deliveries update the same customer.</summary>
[Serializable]
public struct PopcornOrderState
{
    public uint id;
    public PopcornCustomerType customerType;
    public PopcornFlavor first, second;
    public byte delivered;
    public bool waiting;
    public bool chooseAny;
    // 4 Dec (CustomerJourney): the same customer keeps its NPC model at both counters.
    /// <summary>NPC model seed (0 = the order id).</summary>
    public uint lookSeed;
    /// <summary>SERVER bookkeeping: CustomerJourney id (0 = came in from outside).</summary>
    public uint journey;
    /// <summary>The customer came up from the line: it starts AT the counter (no walk in).</summary>
    public bool atCounter;
    /// <summary>Set when the order ends: a walker took the customer over, so it vanishes at once (no walk out).</summary>
    public bool handedOff;
    public uint Seed => lookSeed != 0 ? lookSeed : id;
    public int Count => second == PopcornFlavor.None ? 1 : 2;
    public int DeliveredCount => ((delivered & 1) != 0 ? 1 : 0) + ((delivered & 2) != 0 ? 1 : 0);
    public bool Complete => DeliveredCount >= Count;

    public static PopcornOrderState Create(uint id, PopcornCustomerType type, PopcornFlavor first, PopcornFlavor second = PopcornFlavor.None) =>
        new PopcornOrderState { id = id, customerType = type, first = first, second = second, waiting = true };

    public int Match(PopcornFlavor flavor, bool ghostMixed)
    {
        if (!waiting || ghostMixed != (customerType == PopcornCustomerType.Ghost)) return -1;
        if (chooseAny) return (delivered & 1) == 0 && PopcornRecipe.IsOrder(flavor) ? 0 : -1;
        if ((delivered & 1) == 0 && first == flavor) return 0;
        if (second != PopcornFlavor.None && (delivered & 2) == 0 && second == flavor) return 1;
        return -1;
    }

    public void Accept(int index) => delivered |= (byte)(1 << index);

    public string Label()
    {
        string items;
        if (chooseAny)
            items = "YOUR CHOICE: ANY 1 PREPARED ITEM  " + DeliveredCount + "/1";
        else if (second == first)
            items = PopcornRecipe.ItemLabel(first) + " ×2  " + DeliveredCount + "/2";
        else
        {
            items = PopcornRecipe.ItemLabel(first) + "  " + (((delivered & 1) != 0) ? "✓" : "0/1");
            if (second != PopcornFlavor.None)
                items += "\n" + PopcornRecipe.ItemLabel(second) + "  " + (((delivered & 2) != 0) ? "✓" : "0/1");
        }
        return customerType.ToString().ToUpperInvariant() + " CUSTOMER\n" + items +
            (customerType == PopcornCustomerType.Ghost ? "\n+ GHOST FLAVOR ON EACH ITEM" : "\nNO GHOST FLAVOR");
    }
}
