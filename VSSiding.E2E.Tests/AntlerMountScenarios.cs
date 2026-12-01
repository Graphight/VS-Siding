using System.Linq;
using System.Threading.Tasks;
using Atlas.Api;
using Atlas.XUnit;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Xunit;

namespace VSSiding.E2E.Tests;

// An antler mount turns its one box by its block entity's MeshAngleY, so its default box says nothing about the wall it hangs on;
// hosted in a wall's cell it must still clear the panel and take an antler on every facing (#202).
[AtlasWorld(StrictBootDiagnostics = true)]
public class AntlerMountScenarios : AtlasScenarioBase
{
    private const float Panel = 0.25f;

    [AtlasScenario(RollbackWorld = true, StrictIsolation = true)]
    public Task Mount_Should_ClearThePanel_When_HostedOnANorthWall() => AssertMountClearsPanel(BlockFacing.NORTH);

    [AtlasScenario(RollbackWorld = true, StrictIsolation = true)]
    public Task Mount_Should_ClearThePanel_When_HostedOnASouthWall() => AssertMountClearsPanel(BlockFacing.SOUTH);

    [AtlasScenario(RollbackWorld = true, StrictIsolation = true)]
    public Task Mount_Should_ClearThePanel_When_HostedOnAnEastWall() => AssertMountClearsPanel(BlockFacing.EAST);

    [AtlasScenario(RollbackWorld = true, StrictIsolation = true)]
    public Task Mount_Should_ClearThePanel_When_HostedOnAWestWall() => AssertMountClearsPanel(BlockFacing.WEST);

    // panel is the face the wall claims; the mount goes on the open side, where the player stands.
    private async Task AssertMountClearsPanel(BlockFacing panel)
    {
        BlockFacing open = panel.Opposite;
        BlockPos cell = World.Spawn.Offset(0, 2, 0);
        ITestPlayer player = await WallBuilder.JoinBuilder(World);
        World.SetBlock("game:planks-aged-ud", cell.DownCopy());
        await WallBuilder.Raise(World, player, cell, cell.AddCopy(panel), "game:plank-oak", "game:clay-blue");

        // A saw in the off hand layers the wall instead of hosting (SidingWallBlock.OnBlockInteractStart).
        player.Entity.LeftHandItemSlot.Itemstack = null;
        BlockPos stand = cell.AddCopy(open, 2);
        await player.TeleportTo(stand);
        player.Entity.Pos.SetPos(stand.X + 0.5, stand.Y, stand.Z + 0.5);

        var mount = new ItemStack(World.Api.World.GetBlock(new AssetLocation("game:antlermount")));
        mount.Attributes.SetString("type", "square");
        mount.Attributes.SetString("material", "aged");
        player.Entity.RightHandItemSlot.Itemstack = mount;
        var place = new BlockSelection
        {
            Position = cell.Copy(), Face = open, HitPosition = new Vec3d(0.5 + open.Normali.X * 0.5, 0.5, 0.5 + open.Normali.Z * 0.5),
        };
        Assert.True(World.BlockAt(cell).OnBlockInteractStart(player.Entity.World, player.Player, place));

        Cuboidf[] own = World.BlockAt(cell).GetSelectionBoxes(World.Api.World.BlockAccessor, cell)
            .Where(box => box.GetType().Name != "PanelSelectionBox").ToArray();
        bool clear = own.Length > 0 && own.All(box => ClearOf(box, panel));

        // A click aimed from the room at the mount's middle, through the game's own ray test, picks the box nearest the player.
        player.Entity.RightHandItemSlot.Itemstack = new ItemStack(World.Api.World.GetItem(new AssetLocation("game:antler-whitetail-01")));
        BlockSelection? hit = null;
        EntitySelection? entity = null;
        World.Api.World.RayTraceForSelection(
            new Vec3d(cell.X + 0.5 + open.Normali.X * 1.5, cell.Y + 0.5, cell.Z + 0.5 + open.Normali.Z * 1.5),
            new Vec3d(cell.X + 0.5 + panel.Normali.X * 0.5, cell.Y + 0.5, cell.Z + 0.5 + panel.Normali.Z * 0.5), ref hit, ref entity);
        if (hit != null) World.BlockAt(cell).OnBlockInteractStart(player.Entity.World, player.Player, hit);
        bool mounted = World.BlockEntityAt<BlockEntityAntlerMount>(cell)?.Inventory[0].Empty == false;

        Assert.Equal(("antlermount", true, true), (World.BlockAt(cell).Code.Path, clear, mounted));
    }

    // Wholly in the open part: clear of the panel's 4/16 at the claimed face.
    private static bool ClearOf(Cuboidf box, BlockFacing panel) => panel.Code switch
    {
        "north" => box.Z1 >= Panel - 1e-4f,
        "south" => box.Z2 <= 1 - Panel + 1e-4f,
        "west" => box.X1 >= Panel - 1e-4f,
        _ => box.X2 <= 1 - Panel + 1e-4f,
    };
}
