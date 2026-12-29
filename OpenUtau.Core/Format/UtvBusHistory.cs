using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    internal sealed record FeedEdit(Guid Track, TrackRouting Before, TrackRouting After);
    internal sealed record RoutingEdit(MixBusBank Before, MixBusBank After, FeedEdit[] Feeds) {
        internal static RoutingEdit Capture(SetMixRoutingCommand command, UtvHistory ids) =>
            new(command.Before, command.After, command.Feeds.Select(f =>
                new FeedEdit(ids.TrackId(f.Track), f.Before, f.After)).ToArray());

        internal SetMixRoutingCommand Restore(UProject project, Dictionary<UTrack, Guid> ids) =>
            new(project, Before, After, Feeds.Select(f => new SetMixRoutingCommand.Feed(
                ids.Single(t => t.Value == f.Track).Key, f.Before, f.After)).ToArray());

        internal void Verify(List<Guid> active, ref MixBusBank bank, Dictionary<Guid, TrackRouting> routes, bool forward) {
            if (Before == null || After == null || Feeds == null || !bank.Same(forward ? Before : After))
                throw new InvalidDataException("UTV mix bus history does not match the project.");
            var touched = new HashSet<Guid>();
            foreach (var feed in Feeds) {
                if (feed == null || feed.Before == null || feed.After == null ||
                        !touched.Add(feed.Track) || !active.Contains(feed.Track) ||
                        !routes[feed.Track].Same(forward ? feed.Before : feed.After))
                    throw new InvalidDataException("UTV send history does not match its track.");
                routes[feed.Track] = forward ? feed.After : feed.Before;
            }
            bank = forward ? After : Before;
            foreach (var id in active) bank.Validate(routes[id]);
        }
    }
}
