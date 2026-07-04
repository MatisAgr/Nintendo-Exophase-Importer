using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using NintendoExophaseImporter.Exophase;
using NintendoExophaseImporter.Settings;

namespace NintendoExophaseImporter
{
    public class NintendoExophaseImporterPlugin : LibraryPlugin
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        public override Guid Id { get; } = Guid.Parse("1f9cc97c-a416-4b2e-b28d-a00fe5048404");
        public override string Name => "Nintendo Exophase Importer";

        public NintendoExophaseSettingsViewModel SettingsViewModel { get; }

        // Snapshot of the last set of entries fetched from Exophase during GetGames.
        // Reused by OnLibraryUpdated to refresh existing games without a second network fetch.
        private List<SwitchGameEntry> lastFetchedEntries;

        public NintendoExophaseImporterPlugin(IPlayniteAPI api) : base(api)
        {
            SettingsViewModel = new NintendoExophaseSettingsViewModel(this);
            Properties = new LibraryPluginProperties { HasSettings = true };
        }

        public override ISettings GetSettings(bool firstRunSettings) => SettingsViewModel;
        public override UserControl GetSettingsView(bool firstRunSettings) => new NintendoExophaseSettingsView();

        /// <summary>
        /// Called by Playnite when the user updates their library (Update Library button).
        /// Returns all Switch games from Exophase so Playnite can create/update DB entries.
        /// </summary>
        public override IEnumerable<GameMetadata> GetGames(LibraryGetGamesArgs args)
        {
            var settings = SettingsViewModel.Settings;

            // Reset so a failed/short-circuited run can't leave OnLibraryUpdated working off stale data.
            lastFetchedEntries = null;

            if (string.IsNullOrWhiteSpace(settings.Username))
            {
                logger.Warn("No Exophase username configured — skipping library update.");
                yield break;
            }

            var client = new ExophaseClient(PlayniteApi, logger);
            string playerId;

            if (string.Equals(settings.CachedUsername, settings.Username, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(settings.CachedPlayerId))
            {
                playerId = settings.CachedPlayerId;
            }
            else
            {
                playerId = client.ResolvePlayerId(settings.Username);
                settings.CachedUsername = settings.Username;
                settings.CachedPlayerId = playerId;
                SavePluginSettings(settings);
            }

            ulong minSeconds = settings.MinPlaytimeMinutes > 0 ? (ulong)settings.MinPlaytimeMinutes * 60UL : 0UL;
            var allEntries = client.GetSwitchGames(playerId, null, args.CancelToken);
            lastFetchedEntries = allEntries;

            foreach (var entry in allEntries)
            {
                args.CancelToken.ThrowIfCancellationRequested();

                if (!((entry.IsSwitch1 && settings.ImportSwitch1) || (entry.IsSwitch2 && settings.ImportSwitch2)))
                    continue;
                if (settings.SkipDemos && IsDemo(entry.Title))
                    continue;
                if (minSeconds > 0 && entry.PlaytimeSeconds < minSeconds)
                    continue;
                if (string.IsNullOrWhiteSpace(entry.Title))
                    continue;

                var platforms = new HashSet<MetadataProperty>();
                if (entry.IsSwitch1 && settings.ImportSwitch1)
                    platforms.Add(new MetadataNameProperty("Nintendo Switch"));
                if (entry.IsSwitch2 && settings.ImportSwitch2)
                    platforms.Add(new MetadataNameProperty("Nintendo Switch 2"));

                var metadata = new GameMetadata
                {
                    Name = entry.Title,
                    GameId = entry.Key,
                    Playtime = settings.ImportPlaytime ? entry.PlaytimeSeconds : 0UL,
                    IsInstalled = false,
                    Platforms = platforms,
                    Source = new MetadataNameProperty("Nintendo"),
                };

                if (settings.ImportLastActivity && entry.LastPlayed.HasValue)
                    metadata.LastActivity = entry.LastPlayed;

                if (!string.IsNullOrWhiteSpace(entry.Url))
                    metadata.Links = new List<Link> { new Link("Exophase", entry.Url) };

                yield return metadata;
            }
        }

        /// <summary>
        /// Runs after a library update. When "Keep playtime of existing games in sync" is enabled,
        /// refreshes Playtime / LastActivity of games already in the database from the freshly
        /// fetched Exophase data. Playnite only imports playtime for *newly added* games during an
        /// update unless its global "Import playtime of games in library" setting is "Always" — which
        /// would also affect other libraries — so we update existing games here, scoped to this plugin only.
        /// </summary>
        public override void OnLibraryUpdated(OnLibraryUpdatedEventArgs args)
        {
            var settings = SettingsViewModel.Settings;
            if (!settings.ForcePlaytimeSync)
                return;

            var entries = lastFetchedEntries;
            if (entries == null || entries.Count == 0)
                return;

            var byKey = new Dictionary<string, SwitchGameEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key))
                    byKey[entry.Key] = entry;
            }

            int updated = 0;
            using (PlayniteApi.Database.Games.BufferedUpdate())
            {
                foreach (var game in PlayniteApi.Database.Games.Where(g => g.PluginId == Id).ToList())
                {
                    if (string.IsNullOrEmpty(game.GameId) || !byKey.TryGetValue(game.GameId, out var entry))
                        continue;

                    bool changed = false;

                    if (settings.ImportPlaytime && game.Playtime != entry.PlaytimeSeconds)
                    {
                        game.Playtime = entry.PlaytimeSeconds;
                        changed = true;
                    }

                    if (settings.ImportLastActivity && entry.LastPlayed.HasValue
                        && game.LastActivity != entry.LastPlayed)
                    {
                        game.LastActivity = entry.LastPlayed;
                        changed = true;
                    }

                    if (changed)
                    {
                        PlayniteApi.Database.Games.Update(game);
                        updated++;
                    }
                }
            }

            if (updated > 0)
                logger.Info($"Kept {updated} existing Nintendo Exophase game(s) in sync.");
        }

        private static bool IsDemo(string title)
        {
            return !string.IsNullOrEmpty(title)
                && Regex.IsMatch(title, @"\bdemo\b", RegexOptions.IgnoreCase);
        }
    }
}
