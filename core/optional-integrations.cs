using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using HarmonyLib;

namespace EpicLootProgressionFix
{
    internal sealed class OptionalIntegrations
    {
        private sealed class Group
        {
            internal string Name, Title;
            internal bool Shared, Failed, Active, Durable;
            internal string[] Plugins;
            internal IntegrationPatches Patches;
            internal readonly HashSet<Type> Snapshots = new HashSet<Type>(), Collected = new HashSet<Type>();
        }
        private readonly Dictionary<Type, Group> owners = new Dictionary<Type, Group>();
        private readonly List<Group> groups = new List<Group>();
        private readonly List<Group> applicationOrder = new List<Group>();
        private readonly ManualLogSource logger;
        private static OptionalIntegrations current;
        internal static IntegrationPatches Preparing { get; private set; }
        internal bool Durable(Type type) => Owner(type)?.Durable == true;
        internal static string Warning => current == null ? null : string.Join("\n", current.groups.Where(group => group.Failed).Select(group => group.Title));

        internal OptionalIntegrations(ManualLogSource log)
        {
            current = this; logger = log;
            Add("quick-stack", "Quick Stack sorting, restocking and controls", true, new[] { PluginIds.QuickStack },
                typeof(QuickStackSorting), typeof(QuickStackKey), typeof(QuickStackSingleItems), typeof(ItemActivity.Restocking));
            Add("favorite-storage", "Personal favorites and inventory borders", true, new[] { PluginIds.QuickStack, PluginIds.ItemStacks }, typeof(PersistentFavorites), typeof(SocketFavorites));
            Add("equipment-slots", "Equipment slots, grave recovery and slot shortcuts", true, new[] { PluginIds.EquipmentAndQuickSlots },
                typeof(EquipmentAndQuickSlots), typeof(EquipmentSlotDrops), typeof(AutoPickupKey), typeof(GraveCarryWeight), typeof(GraveSlotRecovery), typeof(InventorySlotKeys), typeof(RecallSlots.QuickSlots));
            Add("quick-stack-equipment", "Quick Stack equipment-slot protection", true, new[] { PluginIds.QuickStack, PluginIds.EquipmentAndQuickSlots }, typeof(QuickStackEquipmentSlots));
            Add("chest-storage", "Nearby chest supply, cooking and station capacity", true, new[] { PluginIds.AzuCraftyBoxes },
                typeof(AttachedCartMaterials), typeof(BuildMaterialPull), typeof(StationCapacity), typeof(BulkCooking), typeof(BulkProcessing), typeof(BulkFermenting), typeof(StationInputPreviews), typeof(ChestPullingDefaults), typeof(ChestSupplyEligibility), typeof(HelmSimulation.StorageSupply));
            Add("quick-stack-pulling", "Shared chest pulling modes and exclusions", true, new[] { PluginIds.AzuCraftyBoxes, PluginIds.QuickStack }, typeof(ChestSupplySwitch), typeof(QuickStackPullingMode));
            Add("crafting", "Batch crafting, recipe filters and controls", true, new[] { PluginIds.AaaCrafting },
                typeof(CraftingAmountReset), typeof(CraftingBonus), typeof(CraftingFavoritesIndicator), typeof(CraftingUncraftedFilter), typeof(CraftingTutorialOverlay), typeof(CraftingRecipeTooltips));
            Add("crafting-supply", "Batch crafting maximum from nearby supply", true, new[] { PluginIds.AaaCrafting, PluginIds.AzuCraftyBoxes }, typeof(CraftingMaxAmount));
            Add("multi-user-storage", "Shared-chest transfers, consumables and labels", true, new[] { PluginIds.MultiUserChest },
                typeof(PotionBuffRefresh), typeof(StackLabels), typeof(ChestRequestLifetime), typeof(ChestRequestRoom), typeof(ItemActivity.ChestResponses), typeof(ItemActivity.ChestRequests), typeof(HelmSimulation.StorageRequests));
            Add("chest-hotbar", "Chest-to-hotbar transfers", true, new[] { PluginIds.MultiUserChest, PluginIds.EquipmentAndQuickSlots }, typeof(ChestHotbarTransfer));
            Add("item-stacks", "Reward, trader, serving tray and mead-base stacks", true, new[] { PluginIds.ItemStacks }, typeof(BossRewardStacks), typeof(ServingTrayStacks), typeof(TraderStacking));
            Add("rune-stacks", "Rune stack limits and matching", true, new[] { PluginIds.ItemStacks, PluginIds.QuickStack }, typeof(RuneStacks));
            Add("server-checkpoints", "Character checkpoints and verified shutdown", true, new[] { PluginIds.ServerCharacters }, typeof(CharacterCheckpoints));
            Add("server-characters", "Character enrollment, verified saves and private journals", true, new[] { PluginIds.ServerCharacters },
                typeof(FirstJoinEnrollment), typeof(ServerCharacterTemplate), typeof(CoinIncomeChannel), typeof(ItemActivityChannel), typeof(ItemActivity), typeof(TreasureDiscoveries));
            // Spawn placement holds a new creature, unhurt, until FreshCreatureSpawns releases it, so the two turn on and off together.
            Add("star-level-system", "Creature scaling, boss rewards, Nemesis and dungeon resets", true, new[] { PluginIds.StarLevelSystem },
                typeof(StarLevelSystem), typeof(StarLevelLocationNames), typeof(StarLevelModifierIcons), typeof(StarLevelWorldBalance), typeof(StarLevelAuthority), typeof(BossStars), typeof(BountyTargetStrength),
                typeof(CreatureAreaDamage), typeof(CreatureSizeCompatibility), typeof(CreatureSpawnPlacement), typeof(DungeonInteriors), typeof(DungeonOccupancy), typeof(EpicLootStarRewards), typeof(FreshCreatureSpawns), typeof(LateBiomePressure),
                typeof(MiningScaledDropPosition), typeof(ModSettingsCaption), typeof(NemesisFactions), typeof(NemesisHuntingPacks), typeof(NemesisMinibosses), typeof(NemesisScore), typeof(NemesisOverheadHealthBars), typeof(PheromoneLevels), typeof(EggStackLevels), typeof(PoisonConversion),
                typeof(SealColors), typeof(MooseAntlers), typeof(SoulEaterCap), typeof(StarLootScaling), typeof(SummonHealth), typeof(ItemActivity.SpreadLoot));
            Add("drop-tables", "Star drop-roll compatibility", true, new[] { PluginIds.DropThat }, typeof(StarDropRolls));
            Add("discord", "Discord chat, death messages, achievements and startup behavior", true, new[] { PluginIds.DiscordBot },
                typeof(DiscordBot), typeof(AchievementAnnouncements), typeof(DeathFeedWithoutEmbed), typeof(DiscordOnlyNotifications), typeof(DiscordMentions), typeof(DiscordPlayerStatus), typeof(DiscordScreenshotHud), typeof(DiscordStartupHelp), typeof(DiscordGatewayMessages));
            Add("discord-file-log", "Discord records durability", false, new[] { PluginIds.DiscordConnector }, typeof(DiscordConnectorRecords));
            Add("discord-records", "Discord death reports", false, new[] { PluginIds.DiscordConnector }, typeof(DeathLeaderboard));
            Add("discord-presentation", "Discord system-message formatting", false, new[] { PluginIds.DiscordBot, PluginIds.DiscordConnector }, typeof(DiscordSystemMessages));
            Add("death-presentation", "Death-message names and star formatting", false, new[] { PluginIds.DiscordBot, PluginIds.StarLevelSystem }, typeof(DeathMessageFormatting));
            Add("plant-harvest", "Planting controls and area harvesting", false, new[] { PluginIds.PlantEasily }, typeof(BulkPickup), typeof(PlantingGridModifier), typeof(PlantingGridSafety));
            Add("plant-hover", "Plant growth hover text", false, new[] { PluginIds.BetterUi, PluginIds.PlantEverything }, typeof(PlantHoverText));
            Add("better-ui", "Armor, cooking and progress display compatibility", false, new[] { PluginIds.BetterUi }, typeof(ArmorDisplay), typeof(BetterUiProgressLog), typeof(CookingTooltips), typeof(BetterUiCharacterLayout));
            Add("skill-notices", "Skill progress notifications", false, new[] { PluginIds.BetterUi, PluginIds.FortifySkills }, typeof(SkillNotifications));
            Add("fedo-hud", "Personal FedoHud preferences and overlays", false, new[] { PluginIds.FedoHud }, typeof(FedoHudDeaths), typeof(FedoHudPosition), typeof(FedoHudSkills), typeof(FedoHudPreferences), typeof(FedoHudCooking), typeof(StationInputFedo));
            Add("comfort", "Comfort room panel, chips and build actions", false, new[] { PluginIds.ComfortMe }, typeof(ComfortBuildActions), typeof(ComfortChipGain), typeof(ComfortRoomPanel));
            Add("ammo-count", "Ammunition counter placement", false, new[] { PluginIds.AmmoCount }, typeof(AmmoCountBadge));
            Add("ship-stats", "Ship Stats panel while steering", false, new[] { PluginIds.ShipStats }, typeof(ShipStatsHelm));
            Add("terrain-brush-snow", "Deep snow limit for larger terrain brushes", false, new[] { PluginIds.Treadwell }, typeof(TerrainBrushSnow));
            Add("logout-effects", "Logout status snapshots and Rested comfort", false, new[] { PluginIds.LogoutTweaks }, typeof(DeadLogoutEffects), typeof(LogoutRestedComfort));
            Add("sailing", "Sailing ship health and death penalty", true, new[] { PluginIds.Sailing }, typeof(SailingShipHealth), typeof(SailingDeathPenalty));
            Add("carry-weight", "Effective skills in carry weight", true, new[] { PluginIds.SkilledCarryWeight }, typeof(EpicLootSkillLevels));
            Add("fortify-experience", "Inspiration experience compatibility", true, new[] { PluginIds.FortifySkills }, typeof(InspirationAwards));
            Add("kept-fires", "Kept-lit fire compatibility", true, new[] { PluginIds.NoSmokeStayLit }, typeof(KeepLitFires));
            Add("weapon-mist", "Held-weapon mist clearing", true, new[] { PluginIds.BetterWisps }, typeof(WeaponMistRange));
            Add("quick-cart", "Quick cart controls", true, new[] { PluginIds.QuickCart }, typeof(QuickCartKey));
            Add("dyrr-bindings", "Durable world bindings and refusal reasons", true, new[] { PluginIds.Dyrr }, typeof(DyrrBindingStorage), typeof(DyrrRefusalReason));
            Add("tame-riding", "Tame riding stamina, controls, speeds, clearing and Sit", true, new[] { PluginIds.TameRiding }, typeof(TameRiding));
            Add("server-password", "Password box after a refused saved password", false, new[] { PluginIds.FastLink }, typeof(ServerPasswordReset), typeof(FastLinkMenuReload), typeof(FastLinkNameCasing));
            Add("store-and-craft", "StoreAndCraft inventory supply", true, new[] { PluginIds.StoreAndCraft }, typeof(StoreAndCraftInventory));
            // Durable groups apply before the gameplay patches and stay when those fail.
            foreach (var group in groups) group.Durable = group.Name == "dyrr-bindings" || group.Name == "discord-file-log" || group.Name == "server-checkpoints" || group.Name == "discord";
        }

        private void Add(string name, string title, bool shared, string[] plugins, params Type[] types)
        {
            var group = new Group { Name = name, Title = title, Shared = shared, Plugins = plugins,
                Patches = new IntegrationPatches(Plugin.Id + ".integration." + name) };
            groups.Add(group);
            foreach (var type in types) owners.Add(type, group);
        }
        // Owners are fixed once constructed, and hooks of integrations ask for theirs on every update, so each type's owner
        // is found once, through its declaring types.
        private readonly Dictionary<Type, Group> typeOwners = new Dictionary<Type, Group>();
        private Group Owner(Type type)
        {
            if (typeOwners.TryGetValue(type, out var known)) return known;
            Group found = null;
            for (var declaring = type; declaring != null && found == null; declaring = declaring.DeclaringType) owners.TryGetValue(declaring, out found);
            return typeOwners[type] = found;
        }
        internal static bool Enabled(Type type) => current?.Owner(type) is Group group ? group.Active && !group.Failed : true;
        private bool Allowed(Group group)
        {
            if (group.Failed) return false;
            string problem = group.Plugins.Select(PluginIds.UnavailableReason).FirstOrDefault(reason => reason != null);
            if (problem == null) return true;
            Fail(group, problem);
            return false;
        }
        private static void Snapshot(Group group, Type type)
        {
            if (!group.Snapshots.Add(type)) return;
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.IsLiteral || field.IsInitOnly) continue;
                object previous = field.GetValue(null);
                group.Patches.Undo.Add(() => field.SetValue(null, previous));
            }
        }
        internal void Initialize(Type type, Action<IntegrationPatches> initialize, Harmony core)
        {
            var group = Owner(type);
            if (group == null) { initialize(core); return; }
            if (!Allowed(group)) return;
            try
            {
                Snapshot(group, type); Preparing = group.Patches;
                initialize(group.Patches);
            }
            catch (Exception error) { Fail(group, error.GetBaseException().Message); }
            finally { Preparing = null; }
        }
        internal void Collect(Type type, Harmony core)
        {
            var group = Owner(type);
            if (group == null)
            {
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                if (type.IsDefined(typeof(HarmonyPatch), false)) core.CreateClassProcessor(type).Patch();
                return;
            }
            // An applied durable group stays, even when another group's failure has since disabled its plugin.
            if (group.Active)
            {
                if (type.IsDefined(typeof(HarmonyPatch), false) && !group.Collected.Contains(type))
                    throw new InvalidOperationException("Durable integration hooks must be prepared before applying: " + type.Name);
                return;
            }
            if (!Allowed(group)) return;
            try
            {
                Snapshot(group, type); Preparing = group.Patches;
                if (type.IsDefined(typeof(HarmonyPatch), false)) group.Patches.AddClass(type);
                group.Collected.Add(type);
            }
            catch (Exception error) { Fail(group, error.GetBaseException().Message); }
            finally { Preparing = null; }
        }
        internal void Apply(bool durableOnly = false)
        {
            foreach (var group in groups.OrderBy(group => group.Plugins.Length))
            {
                if (group.Active || durableOnly && !group.Durable || !Allowed(group)) continue;
                try { group.Patches.Apply(); group.Active = true; applicationOrder.Add(group); }
                catch (Exception error) { Fail(group, error.GetBaseException().Message); }
            }
        }
        private void Fail(Group group, string reason)
        {
            if (group.Failed) return;
            group.Failed = true; group.Active = false;
            // A failed rollback is fatal: do not call this a safely isolated failure.
            group.Patches.Rollback();
            if (group.Plugins.Length == 1) PluginIds.DisableIntegration(group.Plugins[0], reason);
            string warning = "Optional integration unavailable: " + group.Title + " unavailable: " + reason;
            // A durable group carries a server service or a fix that must not quietly stop.
            if (group.Durable) logger.LogError(warning); else logger.LogWarning(warning);
        }
        internal void Rollback()
        {
            // Apply orders dependency groups before combined integrations. Undo in that actual order, otherwise a
            // later snapshot could reinstall an earlier group's hooks after that group had already been removed.
            foreach (var group in applicationOrder.AsEnumerable().Reverse())
                if (!group.Failed && !group.Durable) { group.Patches.Rollback(); group.Active = false; }
            foreach (var group in groups)
                if (!group.Failed && !group.Durable && !applicationOrder.Contains(group)) group.Patches.Rollback();
        }
        internal void Finish()
        {
            foreach (var group in groups.Where(group => group.Active))
                foreach (var cleanup in group.Patches.Cleanup)
                    try { cleanup(); } catch (Exception error) { logger.LogWarning("Initialization backup cleanup: " + error.GetBaseException().Message); }
        }
        internal static string Capabilities => "1\n" + string.Join("\n", current.groups.Where(group => group.Shared).OrderBy(group => group.Name, StringComparer.Ordinal)
            .Select(group => group.Name + "=" + (group.Active ? "on" : "off") + ":" + string.Join(",", group.Plugins.Where(PluginIds.Installed).OrderBy(id => id, StringComparer.Ordinal))));
        internal static string DescribeMismatch(string received)
        {
            var lines = new HashSet<string>((received ?? "").Split('\n'), StringComparer.Ordinal);
            return string.Join(", ", current.groups.Where(group => group.Shared &&
                !lines.Contains(Capabilities.Split('\n').Single(line => line.StartsWith(group.Name + "=", StringComparison.Ordinal)))).Select(group => group.Title));
        }
    }
}
