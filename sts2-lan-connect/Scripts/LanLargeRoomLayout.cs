using Godot;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;

namespace Sts2LanConnect.Scripts;

// Inspired by Rain156's CC0 RMP multi-row layouts. Keep each original scene,
// instance, player order and signal hookup; only their local transforms change.
internal static class LanLargeRoomLayout
{
    internal readonly record struct Seat(Rect2 Bounds, int Row);
    internal const int VanillaParty = 4;
    private static readonly Vector2 DesignSize = new(1920, 1080);

    internal static Vector2 DesignViewport(Vector2 size) =>
        size.X > 0 && size.Y > 0 ? size : DesignSize;

    internal static Seat[] RestSeats(int count, Vector2 size)
    {
        if (count <= VanillaParty) return [];
        size = DesignViewport(size);
        float center = size.X * .5f;
        float margin = size.X * .08f;
        float gap = MathF.Min(96, size.X * .05f);
        float high = size.Y * .43f;
        float low = size.Y * .87f;
        float rowHeight = (low - high) * .5f;

        // A two-sided aisle keeps the fire visible. Order goes front-left,
        // front-right, then back-left/right, preserving per-player indexing
        // and vanilla's alternating facing/confirmation conventions.
        var seats = new Seat[count];
        for (int row = 0, index = 0; row < 2; row++)
        {
            int occupied = RowCount(count, 2, row);
            bool rightFirst = (index & 1) == 1;
            int left = rightFirst ? occupied / 2 : RowCount(occupied, 2, 0);
            int right = rightFirst ? RowCount(occupied, 2, 0) : occupied / 2;
            float sideWidth = center - margin - gap;
            float leftWidth = MathF.Min(sideWidth, Math.Max(1, left) * 285);
            float rightWidth = MathF.Min(sideWidth, Math.Max(1, right) * 285);
            int pairs = Math.Max(left, right);
            for (int column = 0; column < pairs; column++)
            {
                if (rightFirst)
                {
                    if (column < right)
                        seats[index++] = Cell(center + gap, high + (1 - row) * rowHeight,
                            rightWidth, rowHeight, right, column, row);
                    if (column < left)
                        seats[index++] = Cell(center - gap - leftWidth, high + (1 - row) * rowHeight,
                            leftWidth, rowHeight, left, left - 1 - column, row);
                }
                else
                {
                    if (column < left)
                        seats[index++] = Cell(center - gap - leftWidth, high + (1 - row) * rowHeight,
                            leftWidth, rowHeight, left, left - 1 - column, row);
                    if (column < right)
                        seats[index++] = Cell(center + gap, high + (1 - row) * rowHeight,
                            rightWidth, rowHeight, right, column, row);
                }
            }
        }
        return seats;
    }

    internal static Seat[] MerchantSeats(int count, Vector2 size, float merchantLeft)
    {
        if (count <= VanillaParty) return [];
        size = DesignViewport(size);
        float minX = size.X * .075f;
        float maxX = MathF.Max(minX + 1, MathF.Min(size.X * .61f, merchantLeft - size.X * .027f));
        float top = size.Y * .43f;
        float bottom = size.Y * .90f;
        int rows = (count + 3) / 4;
        float height = (bottom - top) / rows;
        var seats = new Seat[count];
        for (int row = 0, index = 0; row < rows; row++)
        {
            int occupied = RowCount(count, rows, row);
            for (int column = 0; column < occupied; column++)
                seats[index++] = Cell(minX, top + (rows - 1 - row) * height,
                    maxX - minX, height, occupied, occupied - 1 - column, row);
        }
        return seats;
    }

    internal static Seat[] RelicSeats(int count, Vector2 size)
    {
        var seats = new Seat[count];
        if (count == 0) return seats;
        size = DesignViewport(size);
        int rows = (count + 5) / 6;
        int columns = (count + rows - 1) / rows;
        float cellWidth = size.X * .94f / columns;
        float cellHeight = size.Y * .82f / rows;
        for (int row = 0, index = 0; row < rows; row++)
        {
            int occupied = RowCount(count, rows, row);
            float width = cellWidth * occupied;
            for (int column = 0; column < occupied; column++)
            {
                seats[index++] = Cell((size.X - width) / 2, size.Y * .08f + row * cellHeight,
                    width, cellHeight, occupied, column, row);
            }
        }
        return seats;
    }

    private static int RowCount(int total, int rows, int row) =>
        total / rows + (row < total % rows ? 1 : 0);

    private static Seat Cell(float x, float y, float width, float height, int columns, int column, int row)
    {
        width /= columns;
        return new Seat(new Rect2(x + column * width, y, width, height), row);
    }

    internal static void LayoutRest(NRestSiteRoom room, List<Control> slots)
    {
        var seats = RestSeats(room.Characters.Count, room.Size);
        if (seats.Length == 0) return;
        var roomTransform = room.GetGlobalTransform();
        for (int i = 0; i < seats.Length; i++)
        {
            var slot = slots[i];
            var character = room.Characters[i];
            var hitbox = character.Hitbox;
            if (hitbox is null || slot.GetParent() is not Control parent) continue;
            Transform2D hitboxFromSlot = slot.GetGlobalTransform().AffineInverse() * hitbox.GetGlobalTransform();
            var footprint = TransformRect(hitboxFromSlot, new Rect2(Vector2.Zero, hitbox.Size));
            var roomToParent = parent.GetGlobalTransform().AffineInverse() * roomTransform;
            var rawCell = TransformRect(roomToParent, seats[i].Bounds);
            float inset = MathF.Min(9f, MathF.Min(rawCell.Size.X, rawCell.Size.Y) * 0.25f);
            var cell = rawCell.Grow(-inset);
            slot.Scale = Vector2.One * FitScale(cell.Size, footprint.Size, .50f);
            slot.Position = cell.GetCenter() - footprint.GetCenter() * slot.Scale.X;
        }
    }

    internal static void LayoutMerchant(NMerchantRoom room, IReadOnlyList<NMerchantCharacter> visuals,
        IReadOnlyList<Vector2> baseScales)
    {
        var roomTransform = room.GetGlobalTransform();
        var roomSize = DesignViewport(room.Size);
        float left = roomSize.X * .63f;
        if (room.MerchantButton is { } merchant)
        {
            var bounds = TransformRect(roomTransform.AffineInverse() * merchant.GetGlobalTransform(),
                new Rect2(Vector2.Zero, merchant.Size));
            if (bounds.Size.X > 0f) left = bounds.Position.X;
        }
        var seats = MerchantSeats(visuals.Count, roomSize, left);
        if (seats.Length == 0) return;
        var byParent = new Dictionary<Node, List<(NMerchantCharacter Visual, int Row, int Order)>>();
        for (int i = 0; i < seats.Length; i++)
        {
            var visual = visuals[i];
            if (!GodotObject.IsInstanceValid(visual) || visual.GetParent() is not Control parent) continue;
            var cell = seats[i].Bounds;
            Vector2 localFoot = new(cell.GetCenter().X, cell.Position.Y + cell.Size.Y * .84f);
            visual.Position = parent.GetGlobalTransform().AffineInverse() * (roomTransform * localFoot);
            // The merchant scene has no avatar hitbox; these conservative
            // display dimensions leave a lane in front of the purchase button.
            visual.Scale = baseScales[i] * FitScale(cell.Size * .88f, new Vector2(278, 226), .90f);
            float light = 1 - seats[i].Row * .07f;
            visual.Modulate = new Color(light, light, light, visual.Modulate.A);
            if (!byParent.TryGetValue(parent, out var list))
                byParent[parent] = list = new();
            list.Add((visual, seats[i].Row, i));
        }

        // Paint back rows behind front rows while preserving relative order against other siblings.
        foreach (var (parent, items) in byParent)
        {
            int[] slots = items.Select(item => item.Visual.GetIndex()).OrderBy(idx => idx).ToArray();
            var ordered = items.OrderByDescending(item => item.Row).ThenBy(item => item.Order).ToArray();
            for (int k = 0; k < ordered.Length; k++)
                parent.MoveChild(ordered[k].Visual, slots[k]);
        }
    }

    internal static float FitScale(Vector2 cell, Vector2 footprint, float max) =>
        MathF.Min(max, MathF.Min(MathF.Max(1, cell.X) / MathF.Max(1, footprint.X),
            MathF.Max(1, cell.Y) / MathF.Max(1, footprint.Y)));

    internal static Rect2 TransformRect(Transform2D transform, Rect2 rect)
    {
        var corner = transform * rect.Position;
        return new Rect2(corner, Vector2.Zero)
            .Expand(transform * new Vector2(rect.End.X, rect.Position.Y))
            .Expand(transform * new Vector2(rect.Position.X, rect.End.Y))
            .Expand(transform * rect.End);
    }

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
