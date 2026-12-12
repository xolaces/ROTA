namespace ROTA.Shared.DTOs;

// crafting (D-018). Dawn-faithful: named ingredients in, a better-named definition out.

/// <summary>One ingredient line, hydrated with how many the caller actually holds.</summary>
public class CraftIngredientResponse
{
    public string Kind { get; set; } = string.Empty;   // Item | Unit | Legion | Gear
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Rarity { get; set; } = string.Empty;
    /// <summary>
    /// The art reference — an item's artKey or a gear/unit/legion iconPath — so the client draws
    /// the definition's picture rather than guessing a picture from the id. A reforged piece shares
    /// its base piece's art, and its id is not a file.
    /// </summary>
    public string? Art { get; set; }
    public int Required { get; set; }
    public int Owned { get; set; }
    public bool Satisfied { get; set; }

    /// <summary>
    /// Set when the caller owns this ingredient but it is currently equipped, so crafting would
    /// dangle a legion slot or battalion reference. Names where, so the player can go free it.
    /// </summary>
    public string? BlockedBecauseEquipped { get; set; }
}

public class CraftRecipeResponse
{
    public string RecipeId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;   // General | Events | Guild | Special | Reforge

    public string OutputKind { get; set; } = string.Empty;
    public string OutputId { get; set; } = string.Empty;
    public string OutputName { get; set; } = string.Empty;
    public string OutputRarity { get; set; } = string.Empty;
    /// <summary>The output's art reference — see <see cref="CraftIngredientResponse.Art"/>.</summary>
    public string? OutputArt { get; set; }
    /// <summary>The gear slot a Gear output is worn in (Head, Torso, Ring1...); null for other kinds.</summary>
    public string? OutputSlot { get; set; }
    public int OutputQuantity { get; set; }

    public List<CraftIngredientResponse> Ingredients { get; set; } = new();
    public long GoldCost { get; set; }

    public bool CanCraft { get; set; }
    /// <summary>Short reason CanCraft is false, for the button's disabled state.</summary>
    public string? BlockedReason { get; set; }
    /// <summary>True when the caller already owns the output and it is an own-once kind.</summary>
    public bool AlreadyOwned { get; set; }

    /// <summary>
    /// Set when the craft is allowed but has a consequence worth showing before the player commits —
    /// today, that consuming a legion also clears the units slotted into it. The units are kept; the
    /// arrangement is not. Never a block, always a heads-up.
    /// </summary>
    public string? Warning { get; set; }
}

public class CraftCatalogueResponse
{
    public List<CraftRecipeResponse> Recipes { get; set; } = new();
    public long PlayerGold { get; set; }
}

/// <summary>One ingredient line actually taken by a completed craft.</summary>
public class CraftConsumedResponse
{
    public string Kind { get; set; } = string.Empty;   // Item | Unit | Legion | Gear
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
}

public class CraftResponse
{
    public bool Success { get; set; }
    public CraftFailureCode FailureCode { get; set; }
    public string? FailureReason { get; set; }

    public string RecipeId { get; set; } = string.Empty;
    public string OutputKind { get; set; } = string.Empty;
    public string OutputId { get; set; } = string.Empty;
    public string OutputName { get; set; } = string.Empty;
    public int OutputQuantity { get; set; }
    /// <summary>True when the base piece was worn and the slot now wears the reforged one.</summary>
    public bool ReforgedInPlace { get; set; }

    /// <summary>Exactly what the craft took, so the client can show it without a second read.</summary>
    public List<CraftConsumedResponse> Consumed { get; set; } = new();

    public long GoldSpent { get; set; }
    /// <summary>Balance after the craft, so the header updates without a refetch.</summary>
    public long NewPlayerGold { get; set; }

    /// <summary>Slotted units freed when a consumed legion was dissolved. Kept, not destroyed.</summary>
    public int LegionSlotsCleared { get; set; }
}

public enum CraftFailureCode
{
    None               = 0,
    RecipeNotFound     = 1,
    /// <summary>The recipe exists but its event/guild window is not open.</summary>
    RecipeNotAvailable = 2,
    MissingIngredients = 3,
    /// <summary>An ingredient is equipped, slotted, or otherwise referenced — freeing it is the fix.</summary>
    IngredientInUse    = 4,
    InsufficientGold   = 5,
    /// <summary>The output is own-once and the caller already holds it.</summary>
    AlreadyOwned       = 6,
}
