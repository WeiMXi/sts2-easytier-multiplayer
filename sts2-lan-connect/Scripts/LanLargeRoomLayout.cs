using System.Runtime.CompilerServices;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;

namespace Sts2LanConnect.Scripts;

// Multi-player layouts for Rest Site (5-16), Merchant (5-16), and Treasure
// Room relics. Rest Site and Merchant operate purely in the game's native
// anchored containers (BgContainer / CharacterContainer) so they never depend
// on fragile _Ready/Resized global transform timing.
internal static class LanLargeRoomLayout
{
    internal readonly record struct Seat(Rect2 Bounds, int Row);
    internal readonly record struct RestGuide(Vector2 FrontLeft, Vector2 FrontRight, Vector2 BackLeft, Vector2 BackRight, float BaseScale);
    internal readonly record struct RestSeat(Vector2 Position, float Scale, bool IsBackRow, bool IsLeft);
    internal readonly record struct MerchantSeat(Vector2 Position, float Scale, int Row, float Brightness);

    internal const int VanillaParty = 4;
    private static readonly Vector2 DesignSize = new(1920, 1080);
    private const string ExtraLogsMeta = "sts2_lan_extra_logs";
    private static readonly string[] LeftLogPaths = ["RestSiteLLog", "RestSiteLLog3", "RestSiteLighting/RestSiteLLog2"];
    private static readonly string[] RightLogPaths = ["RestSiteRLog", "RestSiteRLog3", "RestSiteLighting/RestSiteRLog2"];
    private static readonly ConditionalWeakTable<Control, RestGuideBox> RestGuides = new();

    private sealed record RestGuideBox(RestGuide Value);

    internal static Vector2 DesignViewport(Vector2 size) =>
        size.X > 0 && size.Y > 0 ? size : DesignSize;

    internal static RestSeat[] RestSeats(int count, RestGuide guide)
    {
        if (count <= VanillaParty) return [];

        float baseScale = guide.BaseScale > 0f ? guide.BaseScale : 0.5f;
        int colsPerSideRow = (count + VanillaParty - 1) / VanillaParty;
        float scale;
        float frontInward;
        float frontDropY;
        Vector2 frontStep;
        Vector2 backStep;
        if (colsPerSideRow <= 2)
        {
            // 5-8 players: preserve exact vanilla Character_1..4 positions and
            // scale, extending outward along both logs (matching RMP).
            scale = baseScale;
            frontInward = 0f;
            frontDropY = 0f;
            frontStep = new Vector2(250f, 35f);
            backStep = new Vector2(240f, -20f);
        }
        else if (colsPerSideRow == 3)
        {
            // 9-12 players: uniform slight scale-down so 3 seats per side-row
            // fit along the logs with clean checkerboard stagger.
            scale = baseScale * 0.86f;
            frontInward = 30f;
            frontDropY = 6f;
            frontStep = new Vector2(206f, 26f);
            backStep = new Vector2(206f, -12f);
        }
        else
        {
            // 13-16 players: 4 seats per side-row with uniform scale and
            // half-step horizontal stagger between front and back rows.
            scale = baseScale * 0.74f;
            frontInward = 60f;
            frontDropY = 12f;
            frontStep = new Vector2(158f, 22f);
            backStep = new Vector2(158f, -12f);
        }

        // Preserve vanilla seat parity and row roles:
        //   sub 0 = Front-Left  (even -> faces right toward fire)
        //   sub 1 = Front-Right (odd  -> FlipX, faces left toward fire)
        //   sub 2 = Back-Left   (even -> faces right, index >= 2 for Osty)
        //   sub 3 = Back-Right  (odd  -> FlipX, faces left, index >= 2 for Osty)
        var seats = new RestSeat[count];
        for (int i = 0; i < count; i++)
        {
            int col = i / VanillaParty;
            int sub = i % VanillaParty;
            bool isLeft = (sub & 1) == 0;
            bool isBack = sub >= 2;
            float sign = isLeft ? -1f : 1f;
            Vector2 anchor = isBack
                ? (isLeft ? guide.BackLeft : guide.BackRight)
                : (isLeft ? guide.FrontLeft : guide.FrontRight);
            Vector2 step = isBack ? backStep : frontStep;
            float inwardShift = isBack ? 0f : frontInward;
            float yShift = isBack ? 0f : frontDropY;
            Vector2 position = new(
                anchor.X - sign * inwardShift + sign * step.X * col,
                anchor.Y + yShift + step.Y * col);
            seats[i] = new RestSeat(position, scale, isBack, isLeft);
        }
        return seats;
    }

    internal static int[] RestDrawOrder(RestSeat[] seats)
    {
        var order = new int[seats.Length];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) =>
        {
            int yCmp = seats[a].Position.Y.CompareTo(seats[b].Position.Y);
            if (yCmp != 0) return yCmp;
            int rowCmp = seats[b].IsBackRow.CompareTo(seats[a].IsBackRow);
            return rowCmp != 0 ? rowCmp : a.CompareTo(b);
        });
        return order;
    }

    internal static MerchantSeat[] MerchantSeats(int count)
    {
        if (count <= VanillaParty) return [];

        int rows = count <= VanillaParty * 2 ? 2 : (count + 3) / 4;
        int maxCols = (count + rows - 1) / rows;
        float scale;
        float startX;
        float startY;
        float colStepX;
        float rowShiftX;
        float rowStepY;
        if (rows == 2 && maxCols <= 3)
        {
            scale = 0.92f;
            startX = 160f;
            startY = 25f;
            colStepX = -215f;
            rowShiftX = -75f;
            rowStepY = -48f;
        }
        else if (rows == 2)
        {
            scale = 0.85f;
            startX = 210f;
            startY = 25f;
            colStepX = -180f;
            rowShiftX = -60f;
            rowStepY = -48f;
        }
        else if (rows == 3)
        {
            scale = 0.78f;
            startX = 220f;
            startY = 35f;
            colStepX = -170f;
            rowShiftX = -45f;
            rowStepY = -44f;
        }
        else
        {
            scale = 0.70f;
            startX = 230f;
            startY = 45f;
            colStepX = -160f;
            rowShiftX = -38f;
            rowStepY = -40f;
        }

        var seats = new MerchantSeat[count];
        for (int row = 0, index = 0; row < rows; row++)
        {
            int occupied = RowCount(count, rows, row);
            float brightness = row == 0 ? 1f : MathF.Max(0.45f, 0.84f - row * 0.12f);
            float rowStartX = startX + rowShiftX * row;
            float y = startY + rowStepY * row;
            for (int col = 0; col < occupied; col++)
            {
                seats[index++] = new MerchantSeat(
                    new Vector2(rowStartX + colStepX * col, y),
                    scale,
                    row,
                    brightness);
            }
        }
        return seats;
    }

    internal static Seat[] RelicSeats(int count, Vector2 size)
    {
        if (count <= 0) return [];
        size = DesignViewport(size);
        var cells = EasyTierHudText.ComputeRelicSeats(count, size.X, size.Y);
        var seats = new Seat[cells.Length];
        for (int i = 0; i < cells.Length; i++)
            seats[i] = new Seat(new Rect2(cells[i].X, cells[i].Y, cells[i].Width, cells[i].Height), cells[i].Row);
        return seats;
    }

    private static int RowCount(int total, int rows, int row) =>
        total / rows + (row < total % rows ? 1 : 0);

    internal static void LayoutRest(NRestSiteRoom room, List<Control> slots)
    {
        int count = room.Characters.Count;
        if (count <= VanillaParty || slots.Count < count ||
            !GodotObject.IsInstanceValid(slots[0]) || !GodotObject.IsInstanceValid(slots[1]) ||
            !GodotObject.IsInstanceValid(slots[2]) || !GodotObject.IsInstanceValid(slots[3]) ||
            slots[0].GetParent() is not Control background || !GodotObject.IsInstanceValid(background)) return;

        // Capture native Character_1..4 positions and scale before any adjustment.
        float nativeScale = slots[0].Scale.X > 0f ? slots[0].Scale.X : 0.5f;
        var guide = RestGuides.GetValue(background, _ => new RestGuideBox(new RestGuide(
            slots[0].Position, slots[1].Position, slots[2].Position, slots[3].Position, nativeScale))).Value;

        EnsureExtraRestLogs(background, slots, count);

        var seats = RestSeats(count, guide);
        for (int i = 0; i < seats.Length; i++)
        {
            var slot = slots[i];
            if (!GodotObject.IsInstanceValid(slot) || slot.GetParent() != background) continue;
            slot.Position = seats[i].Position;
            slot.Scale = Vector2.One * seats[i].Scale;
        }

        // Order character slots by ascending Y so back rows and inner seats
        // always render behind front/outer seats, while leaving the Act
        // background node intact at child index 0.
        var drawOrder = RestDrawOrder(seats);
        for (int i = 0; i < drawOrder.Length; i++)
        {
            var slot = slots[drawOrder[i]];
            if (GodotObject.IsInstanceValid(slot) && slot.GetParent() == background)
                background.MoveChild(slot, background.GetChildCount() - 1);
        }
    }

    private static void EnsureExtraRestLogs(Control bgContainer, List<Control> slots, int playerCount)
    {
        Node? actBackground = null;
        int childCount = bgContainer.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            Node candidate = bgContainer.GetChild(i);
            if (candidate is Control ctrl && slots.Contains(ctrl)) continue;
            actBackground = candidate;
            break;
        }
        if (actBackground is null || !GodotObject.IsInstanceValid(actBackground) || actBackground.HasMeta(ExtraLogsMeta)) return;
        actBackground.SetMeta(ExtraLogsMeta, true);

        ReadOnlySpan<float> extensions = playerCount > VanillaParty * 2
            ? [250f, 420f]
            : [250f];
        for (int tier = 0; tier < extensions.Length; tier++)
        {
            float dx = extensions[tier];
            string suffix = $"LanAuto{tier + 1}";
            foreach (string path in LeftLogPaths)
                DuplicateShiftedLog(actBackground, path, new Vector2(-dx, 0f), suffix + "L");
            foreach (string path in RightLogPaths)
                DuplicateShiftedLog(actBackground, path, new Vector2(dx, 0f), suffix + "R");
        }
    }

    private static void DuplicateShiftedLog(Node root, string nodePath, Vector2 offset, string suffix)
    {
        Node? original = root.GetNodeOrNull<Node>(nodePath);
        Node? parent = original is not null && GodotObject.IsInstanceValid(original) ? original.GetParent() : null;
        if (original is null || parent is null || !GodotObject.IsInstanceValid(parent)) return;

        // DuplicateWithoutSignals (Groups | Scripts | UseInstantiation = 14).
        Node copy = original.Duplicate(14);
        if (copy is null || !GodotObject.IsInstanceValid(copy)) return;
        copy.Name = $"{original.Name}_{suffix}";
        int insertIndex = original.GetIndex();
        parent.AddChild(copy);
        // Keep duplicated logs in the original log layer (behind fire VFX/highlights).
        parent.MoveChild(copy, insertIndex);
        if (original is Control srcCtrl && copy is Control dstCtrl)
            dstCtrl.Position = srcCtrl.Position + offset;
        else if (original is Node2D src2D && copy is Node2D dst2D)
            dst2D.Position = src2D.Position + offset;
    }

    internal static void LayoutMerchant(IReadOnlyList<NMerchantCharacter> visuals, IReadOnlyList<Vector2> baseScales)
    {
        if (visuals.Count <= VanillaParty) return;

        var seats = MerchantSeats(visuals.Count);
        for (int i = 0; i < seats.Length; i++)
        {
            var visual = visuals[i];
            if (!GodotObject.IsInstanceValid(visual)) continue;
            var seat = seats[i];
            Vector2 baseScale = i < baseScales.Count ? baseScales[i] : Vector2.One;
            visual.Position = seat.Position;
            visual.Scale = baseScale * seat.Scale;
            visual.Modulate = new Color(seat.Brightness, seat.Brightness, seat.Brightness, visual.Modulate.A);
        }

        // Back rows (higher indices) draw first; front-right local player (index 0)
        // draws last so front characters always overlap back rows cleanly.
        for (int i = seats.Length - 1; i >= 0; i--)
        {
            var visual = visuals[i];
            if (!GodotObject.IsInstanceValid(visual)) continue;
            if (visual.GetParent() is Node parent && GodotObject.IsInstanceValid(parent))
                parent.MoveChild(visual, parent.GetChildCount() - 1);
        }
    }

    internal static float FitScale(Vector2 cell, Vector2 footprint, float max) =>
        MathF.Min(max, MathF.Min(MathF.Max(1, cell.X) / MathF.Max(1, footprint.X),
            MathF.Max(1, cell.Y) / MathF.Max(1, footprint.Y)));

    internal static int Neighbor(Seat[] seats, int index, int rowOffset)
    {
        int row = seats[index].Row + rowOffset;
        int best = index;
        float distance = float.PositiveInfinity;
        for (int i = 0; i < seats.Length; i++)
        {
            if (seats[i].Row != row) continue;
            float current = MathF.Abs(seats[index].Bounds.GetCenter().X - seats[i].Bounds.GetCenter().X);
            if (current < distance) { best = i; distance = current; }
        }
        return best;
    }
}
