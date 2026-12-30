using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Extensions;
using StardewValley.ItemTypeDefinitions;
using StardewValley.Menus;
using StardewValley.Tools;

namespace InstantFishing
{
    /// <summary>Mod settings saved by SMAPI in config.json.</summary>
    public sealed class ModConfig
    {
        /// <summary>Master switch for the mod.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Skip the waiting time for a fish to bite (about 0.3s after the bobber lands).</summary>
        public bool InstantBite { get; set; } = true;

        /// <summary>Continue fishing automatically at the original bobber tile after each catch.</summary>
        public bool AutoRecast { get; set; } = true;

        /// <summary>Show a non-blocking HUD message when a fish is caught.</summary>
        public bool ShowCatchNotification { get; set; } = true;

        /// <summary>Automatically catch fishing treasure chests and collect their loot into the inventory.</summary>
        public bool AutoCollectTreasure { get; set; } = true;
    }

    /// <summary>The subset of the Generic Mod Config Menu API used by this mod.</summary>
    public interface IGenericModConfigMenuApi
    {
        void Register(IManifest mod, Action reset, Action save, bool titleScreenOnly = false);
        void AddSectionTitle(IManifest mod, Func<string> text, Func<string> tooltip = null);
        void AddParagraph(IManifest mod, Func<string> text);
        void AddBoolOption(IManifest mod, Func<bool> getValue, Action<bool> setValue, Func<string> name, Func<string> tooltip = null, string fieldId = null);
    }

    public sealed class ModEntry : Mod
    {
        private const int InstantBiteDelayMs = 300;
        private const int PendingMinigameSpriteId = 987654321;

        private static ModEntry Instance;
        private static ModConfig Config;
        private static IMonitor MonitorInstance;

        // Auto-fishing session state.
        private static bool _autoActive;
        private static FishingRod _rod;
        private static GameLocation _anchorLocation;
        private static Point _anchorTile;
        private static int _anchorFacing;
        private static Vector2 _anchorBobber;
        private static bool _pendingRecast;
        private static int _caughtAtTick = -1;

        // Reused single HUD toast so quick catches do not flood the HUD message list.
        private static HUDMessage _catchToast;
        private static HUDMessage _chestToast;

        private Harmony _harmony;

        public override void Entry(IModHelper helper)
        {
            Instance = this;
            MonitorInstance = this.Monitor;
            Config = helper.ReadConfig<ModConfig>();
            this.NormalizeConfig();

            string configPath = Path.Combine(helper.DirectoryPath, "config.json");
            if (!File.Exists(configPath))
                helper.WriteConfig(Config);

            this._harmony = new Harmony(this.ModManifest.UniqueID);
            this.ApplyFishingPatches();

            helper.Events.GameLoop.GameLaunched += this.OnGameLaunched;
            helper.Events.GameLoop.UpdateTicked += this.OnUpdateTicked;
        }

        private void NormalizeConfig()
        {
            if (Config == null)
                Config = new ModConfig();
        }

        private void ApplyFishingPatches()
        {
            try
            {
                // Intercept the vanilla minigame entry (after vanilla computed fish size / quality / difficulty / treasure).
                MethodInfo startMinigame = AccessTools.Method(typeof(FishingRod), nameof(FishingRod.startMinigameEndFunction), new[] { typeof(Item) });
                if (startMinigame != null)
                {
                    this._harmony.Patch(
                        startMinigame,
                        postfix: new HarmonyMethod(typeof(ModEntry), nameof(StartMinigamePostfix))
                    );
                }
                else
                {
                    this.Monitor.Log("未找到 FishingRod.startMinigameEndFunction，自动钓鱼核心功能不可用。", LogLevel.Error);
                }

                // Junk / fish pond catches bypass the minigame and call pullFishFromWater directly; intercept them too.
                MethodInfo pullFish = AccessTools.Method(typeof(FishingRod), nameof(FishingRod.pullFishFromWater));
                if (pullFish != null)
                {
                    this._harmony.Patch(
                        pullFish,
                        prefix: new HarmonyMethod(typeof(ModEntry), nameof(PullFishFromWaterPrefix))
                    );
                }
                else
                {
                    this.Monitor.Log("未找到 FishingRod.pullFishFromWater，垃圾/鱼塘的瞬间结算不可用。", LogLevel.Warn);
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"初始化自动钓鱼补丁失败：{ex}", LogLevel.Error);
            }
        }

        private void OnGameLaunched(object sender, GameLaunchedEventArgs e)
        {
            try
            {
                IGenericModConfigMenuApi api = this.Helper.ModRegistry.GetApi<IGenericModConfigMenuApi>("spacechase0.GenericModConfigMenu");
                if (api == null)
                    return;

                api.Register(
                    mod: this.ModManifest,
                    reset: () => Config = new ModConfig(),
                    save: () => this.Helper.WriteConfig(Config),
                    titleScreenOnly: false
                );

                api.AddSectionTitle(this.ModManifest, () => "自动钓鱼");
                api.AddBoolOption(
                    mod: this.ModManifest,
                    getValue: () => Config.Enabled,
                    setValue: value => Config.Enabled = value,
                    name: () => "启用自动钓鱼",
                    tooltip: () => "只需手动抛竿一次；之后自动咬钩、瞬间完美收竿、跳过小游戏并自动继续钓鱼。\n仅单人游戏生效；移动、打开菜单或切换工具会停止自动钓鱼。"
                );
                api.AddBoolOption(
                    mod: this.ModManifest,
                    getValue: () => Config.InstantBite,
                    setValue: value => Config.InstantBite = value,
                    name: () => "立即咬钩",
                    tooltip: () => "抛竿或自动续竿后不再等待随机咬钩时间，约 0.3 秒后直接上鱼。\n关闭后保留原版随机等待时间。"
                );
                api.AddBoolOption(
                    mod: this.ModManifest,
                    getValue: () => Config.AutoRecast,
                    setValue: value => Config.AutoRecast = value,
                    name: () => "上鱼后自动继续",
                    tooltip: () => "每次上鱼后自动在最初抛竿的同一鱼漂位置继续钓鱼，直到你移动/打开菜单/切换工具或体力不足。\n关闭后每次只自动钓一条，之后需要重新抛竿。"
                );
                api.AddBoolOption(
                    mod: this.ModManifest,
                    getValue: () => Config.ShowCatchNotification,
                    setValue: value => Config.ShowCatchNotification = value,
                    name: () => "显示上鱼提示",
                    tooltip: () => "上鱼时用不打断操作的 HUD 提示显示鱼名、尺寸、品质，并标注新图鉴/新纪录；多条一起上钩时显示数量。\n不会暂停游戏，也不会中断连续钓鱼。"
                );
                api.AddBoolOption(
                    mod: this.ModManifest,
                    getValue: () => Config.AutoCollectTreasure,
                    setValue: value => Config.AutoCollectTreasure = value,
                    name: () => "自动收取钓鱼宝箱",
                    tooltip: () => "遇到钓鱼宝箱时视为直接捕获成功，并按原版规则生成宝箱战利品（含金色宝箱、钓鱼大师加成、鱼籽/技能书等），自动放入背包并显示宝箱战利品提示。\n不会弹出需要手动拾取的宝箱界面，连续钓鱼不中断；若背包放不下，则保留原版宝箱界面并停止自动钓鱼。\n关闭后将跳过宝箱，不获得宝箱战利品。"
                );
                api.AddParagraph(this.ModManifest, () => "说明：保留原版鱼种/大小/品质、经验、图鉴、任务、鱼饵与鱼钩消耗、体力消耗。\n停止方式：移动（方向键）、打开菜单、切换工具或按住其他操作。多人游戏会自动保持原版钓鱼。");
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"注册自动钓鱼设置菜单失败（不影响功能）：{ex.Message}", LogLevel.Warn);
            }
        }

        private void OnUpdateTicked(object sender, UpdateTickedEventArgs e)
        {
            if (!Context.IsGameLaunched)
                return;

            try
            {
                if (!_autoActive)
                {
                    TryStartAuto();
                    return;
                }

                if (!ValidateAutoSession())
                {
                    StopAuto("场景、工具或位置发生变化");
                    return;
                }

                if (IsMovementPressed())
                {
                    StopAuto("检测到移动输入");
                    return;
                }

                if (_pendingRecast)
                {
                    // Wait until the queued doneFishing event has been polled by FishingRod.tickUpdate
                    // (one game update later) before starting the next cast.
                    if (Game1.ticks <= _caughtAtTick)
                        return;

                    _pendingRecast = false;
                    if (!Config.AutoRecast)
                    {
                        StopAuto("已钓到鱼（自动继续已关闭）");
                        return;
                    }
                    if (!TryAutoCast())
                        StopAuto("无法继续抛竿（体力不足或位置不可钓）");
                    return;
                }

                FishingRod rod = _rod;
                if (rod == null)
                {
                    StopAuto("钓鱼竿不可用");
                    return;
                }

                // If a catch attempt queued the 1.5s "!" overlay (including AutoHook enchantment or a click),
                // complete it immediately so the minigame is skipped and the next cast starts promptly.
                if (ProcessPendingMinigameOverlays())
                {
                    if (_pendingRecast)
                        return;
                }

                if (rod.isFishing)
                {
                    if (Config.InstantBite && !rod.isNibbling && rod.timeUntilFishingBite > InstantBiteDelayMs)
                        rod.timeUntilFishingBite = InstantBiteDelayMs;

                    if (rod.isNibbling && !rod.hit)
                    {
                        rod.DoFunction(_anchorLocation, (int)rod.bobber.X, (int)rod.bobber.Y, 1, Game1.player);
                        ProcessPendingMinigameOverlays();
                    }
                }
                else if (!rod.isCasting && !rod.castedButBobberStillInAir && !rod.isTimingCast && !rod.isReeling && !rod.pullingOutOfWater && !rod.fishCaught)
                {
                    StopAuto("钓鱼状态已结束");
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"自动钓鱼更新出错，已停止自动钓鱼：{ex}", LogLevel.Error);
                StopAuto("内部错误");
            }
        }

        private static bool ValidateAutoSession()
        {
            if (!Config.Enabled || Context.IsMultiplayer || !Context.IsWorldReady || Game1.isFestival())
                return false;
            if (Game1.activeClickableMenu != null)
                return false;
            Farmer player = Game1.player;
            if (player == null || _rod == null || _anchorLocation == null)
                return false;
            if (Game1.currentLocation != _anchorLocation || player.currentLocation != _anchorLocation)
                return false;
            if (player.CurrentTool != _rod)
                return false;
            if (player.TilePoint != _anchorTile)
                return false;
            return true;
        }

        private static void TryStartAuto()
        {
            if (!Config.Enabled || Context.IsMultiplayer || !Context.IsWorldReady || Game1.isFestival())
                return;
            if (Game1.activeClickableMenu != null)
                return;

            Farmer player = Game1.player;
            if (player == null || player.CurrentTool is not FishingRod rod)
                return;
            if (!rod.isFishing || rod.isNibbling || rod.hit || rod.castedButBobberStillInAir || rod.isCasting || rod.isTimingCast)
                return;
            if (rod.bobber.Value == Vector2.Zero)
                return;

            int tileX = (int)(rod.bobber.X / 64f);
            int tileY = (int)(rod.bobber.Y / 64f);

            _autoActive = true;
            _rod = rod;
            _anchorLocation = Game1.currentLocation;
            _anchorTile = player.TilePoint;
            _anchorFacing = player.FacingDirection;
            _anchorBobber = new Vector2(tileX * 64 + 32, tileY * 64 + 32);
            _pendingRecast = false;
            _caughtAtTick = -1;

            MonitorInstance?.Log($"自动钓鱼已开始：位置 {_anchorLocation.Name}，人物格 ({_anchorTile.X},{_anchorTile.Y})，鱼漂格 ({tileX},{tileY})。", LogLevel.Trace);
        }

        private static bool IsMovementPressed()
        {
            KeyboardState keys = Game1.input.GetKeyboardState();
            if (Game1.isOneOfTheseKeysDown(keys, Game1.options.moveUpButton)
                || Game1.isOneOfTheseKeysDown(keys, Game1.options.moveDownButton)
                || Game1.isOneOfTheseKeysDown(keys, Game1.options.moveLeftButton)
                || Game1.isOneOfTheseKeysDown(keys, Game1.options.moveRightButton))
            {
                return true;
            }

            if (Game1.options.gamepadControls)
            {
                GamePadState pad = Game1.input.GetGamePadState();
                if (Math.Abs(pad.ThumbSticks.Left.X) > 0.25f || Math.Abs(pad.ThumbSticks.Left.Y) > 0.25f)
                    return true;
                if (pad.IsButtonDown(Buttons.DPadUp) || pad.IsButtonDown(Buttons.DPadDown) || pad.IsButtonDown(Buttons.DPadLeft) || pad.IsButtonDown(Buttons.DPadRight))
                    return true;
            }
            return false;
        }

        /// <summary>Remove and complete any pending vanilla "!" catch overlay so startMinigameEndFunction fires immediately.</summary>
        private static bool ProcessPendingMinigameOverlays()
        {
            bool processed = false;
            var sprites = Game1.screenOverlayTempSprites;
            if (sprites == null)
                return false;

            for (int i = sprites.Count - 1; i >= 0; i--)
            {
                TemporaryAnimatedSprite sprite = sprites[i];
                if (sprite == null || sprite.id != PendingMinigameSpriteId)
                    continue;

                sprites.RemoveAt(i);
                processed = true;
                try
                {
                    sprite.unload();
                }
                catch (Exception ex)
                {
                    MonitorInstance?.Log($"立即结算咬钩动画失败：{ex.Message}", LogLevel.Warn);
                }
                if (_pendingRecast)
                    break;
            }
            return processed;
        }

        private static void RemovePendingOverlaysSilently()
        {
            var sprites = Game1.screenOverlayTempSprites;
            if (sprites == null)
                return;
            for (int i = sprites.Count - 1; i >= 0; i--)
            {
                TemporaryAnimatedSprite sprite = sprites[i];
                if (sprite != null && sprite.id == PendingMinigameSpriteId)
                    sprites.RemoveAt(i);
            }
        }

        private static bool TryAutoCast()
        {
            Farmer player = Game1.player;
            FishingRod rod = _rod;
            if (player == null || rod == null || player.CurrentTool != rod || _anchorLocation == null)
                return false;
            if (Game1.currentLocation != _anchorLocation || player.TilePoint != _anchorTile)
                return false;
            if (player.Stamina <= 1f)
                return false;

            int tileX = (int)(_anchorBobber.X / 64f);
            int tileY = (int)(_anchorBobber.Y / 64f);
            if (!_anchorLocation.canFishHere() || !_anchorLocation.isTileFishable(tileX, tileY))
                return false;

            rod.recastTimerMs = 0;
            rod.animations.Clear();
            rod.sparklingText = null;
            rod.lastUser = player;
            rod.originalFacingDirection = _anchorFacing;
            rod.CastDirection = _anchorFacing;
            player.faceDirection(_anchorFacing);

            rod.bobber.Set(_anchorBobber);
            rod.castedButBobberStillInAir = false;
            rod.isFishing = false;
            rod.isNibbling = false;
            rod.isReeling = false;
            rod.hit = false;
            rod.fishCaught = false;
            rod.pullingOutOfWater = false;
            rod.showingTreasure = false;

            rod.DoFunction(_anchorLocation, (int)_anchorBobber.X, (int)_anchorBobber.Y, 1, player);
            rod.recastTimerMs = 0;

            if (!rod.isFishing)
                return false;

            player.CanMove = false;
            return true;
        }

        private static void StopAuto(string reason)
        {
            bool wasActive = _autoActive;
            _autoActive = false;
            _pendingRecast = false;
            _caughtAtTick = -1;

            try
            {
                RemovePendingOverlaysSilently();
                if (_rod != null)
                {
                    _rod.recastTimerMs = 0;
                    _rod.isFishing = false;
                    _rod.isNibbling = false;
                    _rod.isReeling = false;
                    _rod.hit = false;
                    _rod.pullingOutOfWater = false;
                    _rod.castedButBobberStillInAir = false;
                    _rod.fishCaught = false;
                    _rod.showingTreasure = false;
                    _rod.bobber.Set(Vector2.Zero);
                }

                Farmer player = Game1.player;
                if (player != null)
                {
                    player.UsingTool = false;
                    player.CanMove = !Game1.eventUp;
                    player.canReleaseTool = true;
                    player.FarmerSprite.PauseForSingleAnimation = false;
                }
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"停止自动钓鱼时清理状态出错：{ex.Message}", LogLevel.Warn);
            }

            _rod = null;
            _anchorLocation = null;

            if (wasActive)
                MonitorInstance?.Log($"自动钓鱼已停止：{reason}。", LogLevel.Trace);
        }

        /// <summary>
        /// Runs after vanilla startMinigameEndFunction built a BobberBar. We read the vanilla-rolled values,
        /// close the menu immediately, and grant the perfect catch without ever showing the minigame.
        /// </summary>
        private static void StartMinigamePostfix(FishingRod __instance, Item fish)
        {
            if (!Config.Enabled || !_autoActive || Context.IsMultiplayer || Game1.isFestival())
                return;
            if (__instance != _rod || Game1.player == null || Game1.player.CurrentTool != __instance)
                return;

            try
            {
                if (Game1.activeClickableMenu is not BobberBar bobber)
                    return;

                int size = bobber.fishSize;
                int quality = bobber.fishQuality;
                int difficulty = (int)bobber.difficulty;
                bool perfect = bobber.perfect;
                bool bossFish = bobber.bossFish;
                bool treasure = bobber.treasure;
                bool goldenTreasure = bobber.goldenTreasure;
                string baitId = __instance.GetBait()?.QualifiedItemId;

                int numCaught = (bossFish || !(baitId == "(O)774") || !(Game1.random.NextDouble() < 0.25 + Game1.player.DailyLuck / 2.0)) ? 1 : 2;
                if (bobber.challengeBaitFishes > 0)
                    numCaught = bobber.challengeBaitFishes;

                string fishId = fish?.QualifiedItemId ?? bobber.whichFish;
                string setFlag = fish?.SetFlagOnPickup;

                Game1.exitActiveMenu();
                FinishInstantCatch(__instance, Game1.player, fishId, size, quality, difficulty, perfect, fromFishPond: false, setFlag, bossFish, numCaught, treasure, goldenTreasure);
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"瞬间结算鱼时出错，已停止自动钓鱼：{ex}", LogLevel.Error);
                Game1.exitActiveMenu();
                StopAuto("结算出错");
            }
        }

        /// <summary>
        /// Intercepts direct pullFishFromWater calls (junk/trash, algae, fish pond) during auto mode,
        /// which normally start the pull-out animation and require a click to finish.
        /// </summary>
        private static bool PullFishFromWaterPrefix(FishingRod __instance, string fishId, int fishSize, int fishQuality, int fishDifficulty, bool treasureCaught, bool wasPerfect, bool fromFishPond, string setFlagOnCatch, bool isBossFish, int numCaught)
        {
            if (!Config.Enabled || !_autoActive || Context.IsMultiplayer || Game1.isFestival())
                return true;
            if (__instance != _rod || Game1.player == null || Game1.player.CurrentTool != __instance)
                return true;

            try
            {
                FinishInstantCatch(__instance, Game1.player, fishId, fishSize, fishQuality, fishDifficulty, wasPerfect, fromFishPond, setFlagOnCatch, isBossFish, Math.Max(1, numCaught), treasureCaught, false);
                return false;
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"瞬间结算鱼（直接上鱼）时出错，已停止自动钓鱼：{ex}", LogLevel.Error);
                StopAuto("结算出错");
                return true;
            }
        }

        private static void FinishInstantCatch(FishingRod rod, Farmer farmer, string fishId, int size, int quality, int difficulty, bool wasPerfect, bool fromFishPond, string setFlag, bool isBoss, int numCaught, bool treasure, bool goldenTreasure)
        {
            ItemMetadata metadata = ItemRegistry.GetMetadata(fishId);
            string qualifiedId = metadata.QualifiedItemId;
            bool isNewSpecies = qualifiedId.StartsWith("(O)", StringComparison.Ordinal)
                && !farmer.fishCaught.ContainsKey(qualifiedId)
                && qualifiedId != "(O)388"
                && qualifiedId != "(O)390";

            bool recordSize = false;
            if (!Game1.isFestival())
                recordSize = farmer.caughtFish(qualifiedId, size, fromFishPond, numCaught);

            // Match the vanilla XP award in FishingRod.doPullFishFromWater (perfect catch + 40%).
            // Vanilla computes XP from the pre-perfect quality, so do this before the quality upgrade below.
            if (!fromFishPond && metadata.TypeIdentifier == "(O)" && !Game1.isFestival())
            {
                int xp = Math.Max(1, (quality + 1) * 3 + difficulty / 3);
                if (wasPerfect)
                    xp += (int)(xp * 1.4f);
                if (isBoss)
                    xp *= 5;
                farmer.gainExperience(1, xp);
            }

            // Match the vanilla perfect-catch quality upgrade in FishingRod.doPullFishFromWater:
            // silver -> gold, gold/iridium -> iridium (normal quality stays normal).
            if (wasPerfect)
            {
                if (quality >= 2)
                    quality = 4;
                else if (quality >= 1)
                    quality = 2;
            }

            bool collectTreasure = treasure && !fromFishPond && Config.AutoCollectTreasure;

            rod.whichFish = metadata;
            rod.fishSize = size;
            rod.fishQuality = quality;
            rod.fromFishPond = fromFishPond;
            rod.setFlagOnCatch = setFlag;
            rod.numberOfFishCaught = numCaught;
            rod.bossFish = isBoss;
            rod.gotTroutDerbyTag = false;
            rod.goldenTreasure = collectTreasure && goldenTreasure;
            rod.lastUser = farmer;

            if (collectTreasure)
            {
                rod.treasureCaught = true;
                rod.fishCaught = false;
                rod.showingTreasure = false;

                FinishTreasureCatch(rod, farmer, fromFishPond, numCaught);
                ShowCatchNotification(qualifiedId, size, quality, numCaught, isNewSpecies, recordSize);
            }
            else
            {
                rod.treasureCaught = false; // treasure skipped when auto-collect is disabled
                ShowCatchNotification(qualifiedId, size, quality, numCaught, isNewSpecies, recordSize);

                // Vanilla final step: consumes bait/tackle on the next tick, creates the item with quality,
                // updates Precision Fishing stats, notifies special orders, and puts it in the inventory.
                rod.doneHoldingFish(farmer);
            }

            rod.recastTimerMs = 0;

            _caughtAtTick = Game1.ticks;
            _pendingRecast = true;

            if (!Config.AutoRecast)
            {
                _autoActive = false;
                _pendingRecast = false;
            }
        }

        /// <summary>
        /// Complete a fishing treasure chest without the minigame or blocking chest menu: let vanilla
        /// generate the exact treasure loot list (including golden chest and mastery bonuses), take the
        /// items into the inventory, and keep the chest menu only if the inventory is full.
        /// </summary>
        private static void FinishTreasureCatch(FishingRod rod, Farmer farmer, bool fromFishPond, int numCaught)
        {
            // openTreasureMenuEndFunction is the vanilla method run when the chest finishes opening.
            // It calls doneFishing(consumeBaitAndTackle: true), increments FishingTreasures, grants the
            // chest XP, rolls loot, and opens an ItemGrabMenu. Passing remainingFish=1 puts the fish as
            // the first item so the fish is settled together with the treasure loot.
            rod.openTreasureMenuEndFunction(1);

            ItemGrabMenu menu = Game1.activeClickableMenu as ItemGrabMenu;
            IList<Item> menuItems = menu?.ItemsToGrabMenu?.actualInventory;
            List<Item> rolledItems = new List<Item>();
            if (menuItems != null)
            {
                for (int i = 0; i < menuItems.Count; i++)
                {
                    if (menuItems[i] != null)
                        rolledItems.Add(menuItems[i]);
                }
            }

            // Close the generated menu; reopen it below only if some items can't fit in the inventory.
            Game1.exitActiveMenu();

            Item fishItem = rolledItems.Count > 0 ? rolledItems[0] : null;
            List<Item> lootItems = rolledItems.Count > 1 ? rolledItems.GetRange(1, rolledItems.Count - 1) : new List<Item>();

            // openTreasureMenuEndFunction calls doneFishing() before CreateFish(), which resets
            // numberOfFishCaught to 1; restore the Challenge Bait multi-catch stack like CreateFish would.
            if (fishItem != null && numCaught > 1 && fishItem.HasTypeObject()
                && fishItem.QualifiedItemId != "(O)79" && fishItem.QualifiedItemId != "(O)842")
            {
                fishItem.Stack = numCaught;
            }

            // Vanilla doneHoldingFish does these in its treasure branch before putting the fish in the inventory.
            if (fishItem != null)
            {
                if ((fishItem.Category == -4 || fishItem.HasContextTag("counts_as_fish_catch")) && !fromFishPond)
                    Game1.player.stats.Increment("PreciseFishCaught", Math.Max(1, numCaught));

                var specialOrders = farmer.team?.specialOrders;
                if (!Game1.isFestival() && !fromFishPond && fishItem.HasTypeObject() && specialOrders != null)
                {
                    foreach (var specialOrder in specialOrders)
                        specialOrder.onFishCaught?.Invoke(farmer, fishItem);
                }
            }

            // Capture loot names/icons before adding items (merging stacks may change item.Stack).
            List<string> lootDescriptions = new List<string>();
            Item lootIcon = null;
            foreach (Item item in lootItems)
            {
                if (item == null)
                    continue;
                lootDescriptions.Add(item.Stack > 1 ? $"{item.DisplayName}×{item.Stack}" : item.DisplayName);
                if (lootIcon == null)
                {
                    try
                    {
                        lootIcon = ItemRegistry.Create(item.QualifiedItemId, 1, 0);
                    }
                    catch
                    {
                        lootIcon = item;
                    }
                }
            }

            List<Item> leftovers = new List<Item>();
            foreach (Item item in rolledItems)
            {
                if (item == null)
                    continue;
                if (!farmer.addItemToInventoryBool(item))
                    leftovers.Add(item);
            }

            if (leftovers.Count > 0 && menu != null && menuItems != null)
            {
                menuItems.Clear();
                foreach (Item leftover in leftovers)
                    menuItems.Add(leftover);
                Game1.activeClickableMenu = menu;
                MonitorInstance?.Log($"钓鱼宝箱：背包已满，{leftovers.Count} 件物品留在宝箱中，自动钓鱼将停止。", LogLevel.Info);
            }

            ShowTreasureNotification(lootDescriptions, lootIcon, leftovers.Count > 0);
        }

        private static void ShowTreasureNotification(List<string> lootDescriptions, Item icon, bool leftoverInChest)
        {
            if (!Config.ShowCatchNotification)
                return;
            if (lootDescriptions.Count == 0 && !leftoverInChest)
                return;

            try
            {
                StringBuilder text = new StringBuilder("钓鱼宝箱：");
                const int maxShown = 4;
                for (int i = 0; i < lootDescriptions.Count && i < maxShown; i++)
                {
                    if (i > 0)
                        text.Append("、");
                    text.Append(lootDescriptions[i]);
                }
                if (lootDescriptions.Count > maxShown)
                    text.Append($" 等{lootDescriptions.Count}件");
                if (lootDescriptions.Count == 0)
                    text.Append("（空）");
                if (leftoverInChest)
                    text.Append("（背包已满，部分留在宝箱中）");

                string message = text.ToString();
                if (_chestToast != null && Game1.hudMessages.Contains(_chestToast))
                {
                    _chestToast.message = message;
                    _chestToast.messageSubject = icon;
                    _chestToast.number = -1;
                    _chestToast.timeLeft = 4500f;
                    _chestToast.transparency = 1f;
                }
                else
                {
                    _chestToast = new HUDMessage(message, 4500f)
                    {
                        messageSubject = icon
                    };
                    Game1.addHUDMessage(_chestToast);
                }
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"显示宝箱提示失败（不影响钓鱼）：{ex.Message}", LogLevel.Trace);
            }
        }

        private static void ShowCatchNotification(string qualifiedId, int size, int quality, int numCaught, bool isNewSpecies, bool recordSize)
        {
            if (!Config.ShowCatchNotification)
                return;

            try
            {
                Item displayItem = ItemRegistry.Create(qualifiedId, 1, Math.Clamp(quality, 0, 4));
                StringBuilder text = new StringBuilder();
                if (isNewSpecies)
                    text.Append("新图鉴！ ");
                if (recordSize)
                    text.Append("新纪录！ ");
                text.Append(displayItem.DisplayName);

                if (size > 0)
                    text.Append($"  {size}cm");

                string qualityText = quality switch
                {
                    1 => "银星",
                    2 => "金星",
                    3 => "铱星",
                    4 => "铱星",
                    _ => ""
                };
                if (qualityText.Length > 0)
                    text.Append($"  [{qualityText}]");

                string message = text.ToString();
                if (_catchToast != null && Game1.hudMessages.Contains(_catchToast))
                {
                    _catchToast.message = message;
                    _catchToast.messageSubject = displayItem;
                    _catchToast.number = numCaught;
                    _catchToast.timeLeft = 3500f;
                    _catchToast.transparency = 1f;
                }
                else
                {
                    _catchToast = new HUDMessage(message, 3500f)
                    {
                        messageSubject = displayItem,
                        number = numCaught
                    };
                    Game1.addHUDMessage(_catchToast);
                }
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"显示上鱼提示失败（不影响钓鱼）：{ex.Message}", LogLevel.Trace);
            }
        }
    }
}
