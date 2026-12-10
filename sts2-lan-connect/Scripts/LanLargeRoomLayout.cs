using System.Runtime.CompilerServices;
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

    private readonly record struct RestSeat(Rect2 Bounds, Vector2 Origin);
    private sealed record RestGuide(Vector2 FrontLeft, Vector2 FrontRight, Vector2 BackLeft, Vector2 BackRight);
    private static readonly ConditionalWeakTable<Control, RestGuide> RestGuides = new();

    private static RestSeat[] RestSeats(int count, Rect2 visible, RestGuide guide)
    {
        float center = (guide.FrontLeft.X + guide.FrontRight.X + guide.BackLeft.X + guide.BackRight.X) * .25f;
        float front = (guide.FrontLeft.Y + guide.FrontRight.Y) * .5f + 44;
        float back = (guide.BackLeft.Y + guide.BackRight.Y) * .5f - 64;
        float seam = (front + back) * .5f - 11;
        float innerGap = Math.Clamp(visible.Size.X * .0625f, 68, 120);

        // Both depth lines follow the authored background (not viewport
        // percentages). Even/odd seats keep the game's matching facing.
        var seats = new RestSeat[count];
        for (int row = 0, index = 0; row < 2; row++)
        {
            int occupied = RowCount(count, 2, row);
            int left = occupied / 2 + (occupied % 2 != 0 && index % 2 == 0 ? 1 : 0);
            int right = occupied - left;
            int leftIndex = 0, rightIndex = 0;
            Vector2 leftGuide = row == 0 ? guide.FrontLeft : guide.BackLeft;
            Vector2 rightGuide = row == 0 ? guide.FrontRight : guide.BackRight;
            float line = row == 0 ? front : back;
            float top = Math.Max(visible.Position.Y + 7, row == 0 ? seam + 6 : back - 113);
            float bottom = Math.Max(top + 1, Math.Min(visible.End.Y - 7, row == 0 ? front + 100 : seam - 6));
            float y = Math.Clamp(line, top, bottom);
            for (int column = 0; column < occupied; column++, index++)
            {
                bool isLeft = index % 2 == 0;
                int columns = isLeft ? left : right;
                float min = isLeft ? Math.Max(visible.Position.X + 7, guide.FrontLeft.X - 340)
                    : Math.Max(visible.Position.X + 7, center + innerGap);
                float max = isLeft ? Math.Min(visible.End.X - 7, center - innerGap)
                    : Math.Min(visible.End.X - 7, guide.FrontRight.X + 340);
                float width = Math.Max(1, max - min);
                float usable = Math.Min(width, columns * 225);
                float first = Math.Clamp((isLeft ? leftGuide.X : rightGuide.X) - usable / 2, min,
                    Math.Max(min, max - usable));
                int cellIndex = isLeft ? columns - 1 - leftIndex++ : rightIndex++;
                var bounds = Cell(first, top, usable, bottom - top, columns, cellIndex, row).Bounds;
                var origin = new Vector2(bounds.GetCenter().X, y);
                seats[index] = new RestSeat(bounds, origin);
            }
        }
        return seats;
    }

    internal static Seat[] MerchantSeats(int count, Vector2 size, float merchantLeft)
    {
        if (count <= VanillaParty) return [];
        size = DesignViewport(size);
        float minX = size.X * .075f;
        // A wider apron keeps the merchant's body, interaction reticle and
        // left-hand hotkey separate from even the rightmost player.
        float maxX = MathF.Max(minX + 1, MathF.Min(size.X * .52f, merchantLeft - size.X * .09f));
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
        int count = room.Characters.Count;
        if (count <= VanillaParty || slots.Count < count || slots[0].GetParent() is not Control background) return;

        // Capture the native positions before changing any of the controls.
        // Background art and these slots share the same coordinate system.
        var guide = RestGuides.GetValue(background, _ => new RestGuide(
            slots[0].Position, slots[1].Position, slots[2].Position, slots[3].Position));
        var backgroundToRoom = room.GetGlobalTransform().AffineInverse() * background.GetGlobalTransform();
        var visible = TransformRect(backgroundToRoom.AffineInverse(), new Rect2(Vector2.Zero, DesignViewport(room.Size)));
        var seats = RestSeats(count, visible, guide);
        for (int i = 0; i < seats.Length; i++)
        {
            var slot = slots[i];
            var character = room.Characters[i];
            var hitbox = character.Hitbox;
            if (hitbox is null || slot.GetParent() != background) continue;
            Transform2D localFromGlobal = slot.GetGlobalTransform().AffineInverse();
            var footprint = TransformRect(localFromGlobal * hitbox.GetGlobalTransform(), new Rect2(Vector2.Zero, hitbox.Size));
            // Center the actual seated character, not its asymmetrical
            // click box. Use the box only to fit each individual footprint.
            Vector2 artOrigin = localFromGlobal * character.GlobalPosition;
            footprint.Position -= artOrigin;
            var bounds = seats[i].Bounds;
            var origin = seats[i].Origin;
            float scale = FitRestFootprint(footprint, origin, bounds);
            slot.Scale = Vector2.One * scale;
            slot.Position = origin - artOrigin * scale;
        }
    }

    private static float FitRestFootprint(Rect2 footprint, Vector2 origin, Rect2 bounds)
    {
        float padding = Math.Min(7, bounds.Size.X * .12f);
        float left = (origin.X - bounds.Position.X - padding) / Math.Max(1, -footprint.Position.X);
        float right = (bounds.End.X - origin.X - padding) / Math.Max(1, footprint.End.X);
        float top = (origin.Y - bounds.Position.Y) / Math.Max(1, -footprint.Position.Y);
        float bottom = (bounds.End.Y - origin.Y) / Math.Max(1, footprint.End.Y);
        return Math.Clamp(Math.Min(Math.Min(left, right), Math.Min(top, bottom)), .01f, .50f);
    }

    internal static void LayoutMerchant(NMerchantRoom room, IReadOnlyList<NMerchantCharacter> visuals,
        IReadOnlyList<Vector2> baseScales)
    {
        var roomTransform = room.GetGlobalTransform();
        var roomFromGlobal = roomTransform.AffineInverse();
        var roomSize = DesignViewport(room.Size);
        float left = roomSize.X * .63f;
        if (room.MerchantButton is { } merchant)
        {
            var bounds = TransformRect(roomFromGlobal * merchant.GetGlobalTransform(),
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
            var parentFromRoom = parent.GetGlobalTransform().AffineInverse() * roomTransform;
            visual.Position = parentFromRoom * localFoot;
            // The merchant scene has no avatar hitbox. Fit a conservative
            // footprint after accounting for the authored per-avatar scale
            // and the scene container, not just the nominal local sprite.
            var roomFromAvatar = parentFromRoom.AffineInverse() * Transform2D.Identity.Scaled(baseScales[i]);
            var footprint = TransformRect(roomFromAvatar, new Rect2(-139, -226, 278, 226));
            visual.Scale = baseScales[i] * FitScale(cell.Size * .85f, footprint.Size, .90f);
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
            bool alreadyOrdered = true;
            for (int k = 0; k < ordered.Length; k++)
            {
                if (ordered[k].Visual.GetIndex() != slots[k]) { alreadyOrdered = false; break; }
            }
            if (alreadyOrdered) continue;
            int endIndex = parent.GetChildCount() - 1;
            for (int k = 0; k < ordered.Length; k++)
                parent.MoveChild(ordered[k].Visual, endIndex);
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
