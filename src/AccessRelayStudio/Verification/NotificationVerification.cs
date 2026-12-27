using AccessRelayStudio.Core;

internal static class NotificationVerification
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "AccessRelay-notification-check-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "notifications.json");
        try
        {
            var clock = new Clock();
            var delivered = new List<StudioNotification>();
            using (var center = new StudioNotifications(path, clock))
            {
                center.Delivering += delivered.Add;
                var game = center.For("example", "Example game", hasPage: true);
                var audio = center.For("example-audio", "Example audio", hasPage: false);

                game.Post(new("A line\nbreak") { Title = "  Ready  ", Tone = NotificationTone.Success, OffersPage = true });
                Check(Items(center) is [{ Source: "example", SourceName: "Example game", Title: "Ready", Message: "A line break", OffersPage: true, Read: false, Quiet: false }] && delivered.Count == 1, "A message was not kept and shown.");
                game.Post(new(" \n"));
                Check(Items(center).Length == 1, "An empty message was kept.");
                audio.Post(new(new string('x', 600)) { OffersPage = true });
                Check(Items(center)[0] is { OffersPage: false, Message.Length: <= 500 }, "An add-on without a page offered one, or its text was not shortened.");

                // A warning from every frame is one message until it stops for a while.
                delivered.Clear();
                for (int frame = 0; frame < 100; frame++) { clock.Now += TimeSpan.FromSeconds(1); game.Post(new("Meter not found") { Tone = NotificationTone.Warning }); }
                Check(Items(center).Count(item => item.Message == "Meter not found") == 1 && delivered.Count == 1, "A repeated message was not combined.");
                clock.Now += TimeSpan.FromMinutes(1); game.Post(new("Meter not found") { Tone = NotificationTone.Warning });
                Check(delivered.Count == 2, "A message that came back later was hidden.");

                // The latest result replaces the last, and shows again even when the words are the same.
                delivered.Clear();
                for (int shot = 0; shot < 3; shot++) game.Post(new("Excellent") { Key = "result", LiveOnly = true });
                Check(Items(center).Count(item => item.Key == "result") == 1 && Items(center)[0] is { Read: true, Quiet: true } && delivered.Count == 3, "Live results were combined or marked unread.");
                audio.Withdraw("result");
                Check(Items(center).Any(item => item.Key == "result"), "An add-on withdrew another add-on's message.");
                game.Withdraw("result");
                Check(!Items(center).Any(item => item.Key == "result"), "A message was not withdrawn.");

                delivered.Clear();
                center.SetMuted("example", true);
                game.Post(new("Muted")); game.Post(new("Muted result") { LiveOnly = true });
                Check(delivered.Count == 0 && Items(center).Single(item => item.Message == "Muted") is { Quiet: true, Read: false }, "A muted add-on still showed a pop-up, or its message was lost.");
                center.Post("example", "Example game", new("Asked for") { LiveOnly = true }, requested: true);
                Check(delivered.Count == 1, "The answer to a button press was hidden.");
                center.Post("example", "Example game", new("Background") { Quiet = true });
                Check(delivered.Count == 1, "A quiet message was shown.");

                center.MarkRead(Items(center).Single(item => item.Message == "Muted").Id);
                Check(Items(center).Single(item => item.Message == "Muted").Read && Items(center).Any(item => !item.Read), "Closing one pop-up did not mark only that message read.");
                center.MarkRead();
                Check(Items(center).All(item => item.Read), "Messages stayed unread.");
                for (int index = 0; index < 90; index++) game.Post(new("Message " + index));
                Check(Items(center).Count(item => item.Source == "example") == 40 && Items(center).Any(item => item.Source == "example-audio"), "A busy add-on pushed out another add-on's message.");
                Check(center.Overlay == NotificationOverlay.Default, "A new overlay did not start at the default appearance.");
                foreach (var invalid in new NotificationOverlay[] { new(FontSize: 13), new(FontSize: 37),
                    new(Transparency: -1), new(Transparency: 101), new(TextColor: "#fffffg"),
                    new(BackgroundColor: "red"), new(Position: (NotificationPosition)9) })
                {
                    try { center.SetOverlay(invalid); throw new Exception("An invalid overlay was accepted."); }
                    catch (InvalidDataException) { }
                }
                foreach (var position in Enum.GetValues<NotificationPosition>())
                {
                    var appearance = new NotificationOverlay(Position: position, Transparency: 100);
                    int x = NotificationOverlay.Offset(800, 160, 14, appearance.Column);
                    int y = NotificationOverlay.Offset(450, 50, 16, appearance.Row);
                    Check(x == new[] { 14, 320, 626 }[(int)position % 3] &&
                        y == new[] { 16, 200, 384 }[(int)position / 3] && appearance.Opacity == 0,
                        "An overlay position or opacity was wrong.");
                }
                Check(NotificationOverlay.Offset(80, 80, 16, 2) == 0 && NotificationOverlay.Offset(80, 74, 16, 0) == 3,
                    "The overlay could spill outside a narrow window.");
                center.SetOverlay(new(26, 65, "#FAEFAC", "#223345", NotificationPosition.TopRight));
                center.SetDelivery(NotificationDelivery.Windows);
            }
            using (var center = new StudioNotifications(path, clock))
            {
                Check(Items(center).Length == 41 && center.Delivery == NotificationDelivery.Windows, "Notifications were not kept after a restart.");
                Check(center.Overlay == new NotificationOverlay(26, 65, "#FAEFAC", "#223345", NotificationPosition.TopRight)
                    && center.Overlay.Opacity == .35, "Overlay preferences were not kept after restart.");
                center.Delivering += delivered.Add; delivered.Clear();
                center.For("example", "Example game", true).Post(new("Still muted"));
                Check(delivered.Count == 0, "The pop-up choice was not kept.");
                center.Dismiss(Items(center)[0].Id);
                Check(Items(center).Length == 40, "A message was not removed.");
                center.Clear();
                Check(Items(center).Length == 0, "Messages were not cleared.");
            }
            File.WriteAllText(path, """{"delivery":"studioOnly","overlay":{"position":"invalid"}}""");
            using (var damagedStyle = new StudioNotifications(path, clock))
                Check(damagedStyle.Delivery == NotificationDelivery.StudioOnly && damagedStyle.Overlay == NotificationOverlay.Default,
                    "Damaged overlay preferences affected delivery.");
            foreach (string damaged in new[] { "{", "null", "[]", """{"items":[null,{}],"sources":[null],"delivery":"windows"}""" })
            {
                File.WriteAllText(path, damaged);
                using var center = new StudioNotifications(path, clock);
                Check(Items(center).Length == 0, "A damaged file was not ignored.");
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        Console.WriteLine("SUCCESS notifications.");
    }

    private static StudioNotification[] Items(StudioNotifications center) =>
        (StudioNotification[])center.State().GetType().GetProperty("items")!.GetValue(center.State())!;
}
