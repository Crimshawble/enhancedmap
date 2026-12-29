using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace EnhancedMap
{
    // Ink and quill made with Enhanced Map's simpler recipe (a bowl of water, charcoal, resin and a feather) is enough
    // for a number of maps, then runs out and leaves its bowl. It is the game's own item with two marks on the stack:
    // how many maps it was made for and which bowl it came from. Without them (made with the game's own recipe, or
    // from before 1.13.66) it never runs out. Writing in books and naming maps cost nothing, as with the game's.
    public class CarbonInk : CollectibleBehavior
    {
        public const int Maps = 15;
        const string MapsKey = "enhancedmapInk", BowlKey = "enhancedmapBowl", LeftKey = "durability"; // (the game's own key)

        public CarbonInk(CollectibleObject collectible) : base(collectible) { }

        static int MadeFor(ItemStack stack) => stack?.Attributes?.GetInt(MapsKey) ?? 0;

        // Crafted from a fired bowl and charcoal: ours. (The game's own recipe uses black dye.)
        public override void OnCreatedByCrafting(ItemSlot[] inputs, ItemSlot output, IRecipeBase recipe, ref EnumHandling handling)
        {
            base.OnCreatedByCrafting(inputs, output, recipe, ref handling);
            string bowl = null;
            bool charcoal = false;
            foreach (ItemSlot slot in inputs)
            {
                AssetLocation code = slot?.Itemstack?.Collectible?.Code;
                if (code == null) continue;
                if (code.Path == "charcoal") charcoal = true;
                else if (slot.Itemstack.Class == EnumItemClass.Block && code.Path.StartsWith("bowl-") && code.Path.EndsWith("-fired")) bowl = code.ToString();
            }
            if (bowl == null || !charcoal || output?.Itemstack == null) return;
            output.Itemstack.Attributes.SetInt(MapsKey, Maps);
            output.Itemstack.Attributes.SetString(BowlKey, bowl);
        }

        // The game shows the rest by itself: the bar in the slot and "Durability: 12 / 15"
        public override int GetMaxDurability(ItemStack stack, int durability, ref EnumHandling handling)
        {
            int maps = MadeFor(stack);
            if (maps <= 0) return base.GetMaxDurability(stack, durability, ref handling);
            handling = EnumHandling.Handled;
            return maps;
        }

        public override void GetHeldItemInfo(ItemSlot slot, StringBuilder text, IWorldAccessor world, bool debug)
        {
            base.GetHeldItemInfo(slot, text, world, debug);
            if (MadeFor(slot?.Itemstack) > 0) text.AppendLine(Lang.Get("enhancedmap:carbonink-info"));
        }

        // One map drawn (server side). What no longer fits in the slot comes back: the bowl once the ink has run out,
        // or the unused rest of a stack
        public static ItemStack Use(IWorldAccessor world, ItemSlot slot)
        {
            ItemStack ink = slot?.Itemstack;
            if (MadeFor(ink) <= 0) return null;
            int left = ink.Collectible.GetRemainingDurability(ink) - 1;
            ItemStack back = null;
            if (left <= 0)
            {
                Block bowl = world.GetBlock(new AssetLocation(ink.Attributes.GetString(BowlKey, "game:bowl-fire-fired")));
                if (bowl != null && bowl.Id != 0) back = new ItemStack(bowl);
                slot.TakeOut(1);
            }
            else
            {
                if (ink.StackSize > 1) back = slot.TakeOut(ink.StackSize - 1);
                slot.Itemstack.Attributes.SetInt(LeftKey, left);
            }
            slot.MarkDirty();
            return back;
        }

        public static void Use(ICoreServerAPI sapi, IServerPlayer player)
        {
            if (player.WorldData.CurrentGameMode == EnumGameMode.Creative) return; // as with the game's tools
            ItemStack back = Use(sapi.World, player.Entity.LeftHandItemSlot);
            if (back != null && !player.InventoryManager.TryGiveItemstack(back, true)) sapi.World.SpawnItemEntity(back, player.Entity.Pos.XYZ);
        }
    }
}
