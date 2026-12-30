using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using static Template;

static class PortraitChecks
{
    public static void Run(string root)
    {
        foreach (string layout in new[] { "solo", "twins", "reverse", "visibility", "distinct", "split" })
        {
            string folder = Path.Combine(root, layout);
            Check(Path.Combine(folder, "original.ydlp"), layout);
            if (layout == "twins")
            {
                Check(Path.Combine(folder, "modified.ydlp"), layout);
                Check(Path.Combine(folder, "undo.ydlp"), layout);
            }
            Console.WriteLine($"PASS runtime material groups {layout}");
        }
    }

    static void Check(string book, string layout)
    {
        var scene = Workspace.Open(book).Current;
        using var play = scene.Playback(scene.Doc);
        Verify(play, layout, null);
        if (layout != "twins") return;

        // Two instances deliberately share one actual light receiver and rest scene.
        // Only Yukiori assigns the runtime character group of each playback entry.
        Guid receiver = Guid.NewGuid();
        var actor = play.SampleDrawPlan().Items.First();
        var (model, path) = scene.Models[actor.StoredIndex];
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model,
            name => Raster.Texture(Path.GetDirectoryName(path)!, name));
        var shared = new OriginalFrameScene(surface, outline, actor.Frame.OutlineOptions,
            materials: PmxOriginalFrameAdapter.FromMaterials(model).Select(f => f with { LightReceiverObjectId = receiver }));
        var rest = play.Plan.Models.ToDictionary(m => (int)m.Source.Index, _ => shared);
        using var together = new PmmProjectPlayback(play.Plan, rest, (_, _) => throw new NotSupportedException("physics"));
        Verify(together, layout, receiver);
    }

    static void Verify(PmmProjectPlayback play, string layout, Guid? receiver)
    {
        // A new playback need only preserve the partition, never the previous GUID values.
        var groups = new Dictionary<(PmmDrawableKind, int), Guid>();
        foreach (int frame in new[] { 0, 28, 29, 30, 33, 34, 39, 40, 44, 45 })
        {
            play.Seek(frame);
            var items = play.SampleDrawPlan().Items;
            Require(items.Count == (layout == "solo" ? 1 : 2), "wrong portrait count");
            foreach (var item in items)
            {
                var id = (item.Kind, item.StoredIndex);
                Require(item.Kind == PmmDrawableKind.Model && item.StoredIndex is 7 or 19, "unexpected actor");
                bool hide = layout == "visibility" && (item.StoredIndex == 7
                    ? frame is >= 29 and < 34 : frame is >= 39 and < 44);
                Require(item.Visible == !hide, "visibility mismatch");
                var flags = item.Frame.Materials;
                Guid group = flags.First().CharacterGroupId;
                Require(group != Guid.Empty && flags.All(f => f.CharacterGroupId == group && f.LightReceiverObjectId == receiver),
                    "lost group or changed receiver");
                groups.TryAdd(id, group);
                Require(groups[id] == group, "group changed on seek");
            }
            Require(groups.Count == items.Count && groups.Values.Distinct().Count() == items.Count, "cross-actor group");
            var shown = items.Where(i => i.Visible).OrderBy(i => i.DrawOrderIndex).ToArray();
            if (shown.Length == 2)
                Require(shown[0].StoredIndex == (layout == "reverse" ? 19 : 7), "draw order mismatch");
            Require(play.Frame.Materials.SequenceEqual(shown.SelectMany(i => i.Frame.Materials)),
                "published material order or flags differ from the sampled actors");
        }
    }
}
