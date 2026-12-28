using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Game.Rust.Cui;
using UnityEngine;
using UnityEngine.Networking;

namespace Oxide.Plugins
{
    [Info("ObserverShop", "Amateur Dynamics", "2.2.1")]
    [Description("OBSERVER shop in one plugin: button next to the backpack, own menu over the inventory, helicopter signals, crafting, tier smoke, jackpot.")]
    public class ObserverShop : RustPlugin
    {
        // Replaces ObserverHeliSignals and ObserverHeliSmoke. Economics is only the wallet, ObserverBosses only builds the helicopter.
        // The menu is an ordinary interface on the Overlay layer, so it opens over the inventory with one message:
        // nothing is closed, delayed or sent again, so there is nothing to blink.

        [PluginReference] private Plugin Economics, ObserverBosses;

        private const string ButtonName = "ObserverShopUI";
        private const string MenuName = "ObserverShopMenu";
        private const string BodyName = "ObserverShopMenuBody";
        private const string LabelName = "ObserverShopSignal";
        private const string CountdownName = "ObserverShopCountdown";
        private const string BackgroundSprite = "assets/content/ui/ui.background.tiletex.psd";
        private const string Signal = "supply.signal";
        private const string OldPlugin = "ObserverHeliSignals", OldButton = "ObserverShopButton";
        private const string Bypass = "observershop.bypass", OldBypass = "observerhelisignals.bypass";
        private const float SlotStep = 64f; // hotbar slot 60 + gap 4
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        #region Config and data

        private class Tier
        {
            [JsonProperty("Name")] public string Name;
            [JsonProperty("Signal skin id")] public ulong Skin;
            [JsonProperty("Price in gold")] public double Price;
            [JsonProperty("Can be bought")] public bool Buy = true;
            [JsonProperty("Can be crafted")] public bool Craft = true;
            [JsonProperty("Workbench level")] public int Workbench;
            [JsonProperty("Ingredients", ObjectCreationHandling = ObjectCreationHandling.Replace)] public Dictionary<string, int> Ingredients = new Dictionary<string, int>();
            [JsonProperty("Color")] public string Color;
            [JsonProperty("Smoke prefab")] public string Smoke;
        }

        private class Boss
        {
            [JsonProperty("Name")] public string Name;
            [JsonProperty("Type (helicopter or bradley)")] public string Type;
            [JsonProperty("Full health")] public float Health;
            [JsonProperty("Gold ObserverGold pays for the whole fight, kill + crates")] public double Gold;
        }

        private class ShopConfig
        {
            [JsonProperty("Jackpot enabled")] public bool Jackpot = true;
            [JsonProperty("Jackpot chance percent")] public double JackpotChance = 5;
            [JsonProperty("Jackpot multiplier")] public double JackpotMultiplier = 10;
            [JsonProperty("Jackpot bosses", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Boss> Bosses = new List<Boss>
            {
                new Boss { Name = "Easy helicopter", Type = "helicopter", Health = 5000, Gold = 3 },
                new Boss { Name = "Medium helicopter", Type = "helicopter", Health = 6750, Gold = 5 },
                new Boss { Name = "Hard helicopter", Type = "helicopter", Health = 8500, Gold = 8 },
                new Boss { Name = "Expert helicopter", Type = "helicopter", Health = 10250, Gold = 11 },
                new Boss { Name = "Elite helicopter", Type = "helicopter", Health = 12000, Gold = 14 },
            };
            [JsonProperty("Copy position and background from Backpacks.json")] public bool CopyBackpacks = true;
            [JsonProperty("Background color (used without Backpacks.json)")] public string Color = "0.969 0.922 0.882 0.035";
            [JsonProperty("Backpack offsets min (used without Backpacks.json)")] public string OffsetsMin = "185 18";
            [JsonProperty("Backpack offsets max (used without Backpacks.json)")] public string OffsetsMax = "245 78";
            [JsonProperty("Button image URL")] public string ImageUrl = "https://raw.githubusercontent.com/CodeSnikLab/CodeSnikLab-OBSERVER-Assets/main/shop/observer-shop-button.png";
            [JsonProperty("Player cooldown seconds")] public int PlayerCooldown = 1200;
            [JsonProperty("Global cooldown seconds")] public int GlobalCooldown = 120;
            [JsonProperty("Arrival radius meters")] public float ArrivalRadius = 85f;
            [JsonProperty("Longest flight seconds")] public float LongestFlight = 120f;
            [JsonProperty("Smoke seconds")] public float SmokeSeconds = 60f;
            [JsonProperty("Helicopter tiers", ObjectCreationHandling = ObjectCreationHandling.Replace)] public List<Tier> Tiers;
        }

        private static List<Tier> DefaultTiers()
        {
            // Skins are those of ObserverHeliSignals: signals already in players' boxes go on working.
            string[] names = { "I \u2014 Easy", "II \u2014 Medium", "III \u2014 Hard", "IV \u2014 Expert", "V \u2014 Elite" };
            double[] price = { 4, 8, 12, 18, 25 };
            int[] bench = { 1, 2, 2, 3, 3 };
            string[] color = { "0.28 0.9 0.44 1", "0.25 0.72 1 1", "0.95 0.95 0.95 1", "1 0.48 0.2 1", "0.93 0.23 0.35 1" }; // the colours of the smoke
            string[] smoke = { "romancandle-green", "romancandle-blue", "volcanofirework", "mortarorange", "volcanofirework-red" };
            var list = new List<Tier>();
            for (int i = 0; i < 5; i++) list.Add(new Tier
            {
                Name = "Heli Signal " + names[i], Skin = 920026121101UL + (ulong)i, Price = price[i], Workbench = bench[i], Color = color[i],
                Smoke = "assets/prefabs/deployable/fireworks/" + smoke[i] + ".prefab",
                Ingredients = new Dictionary<string, int> { { "metal.fragments", 100 + i * 50 }, { "gunpowder", 30 + i * 20 } }
            });
            return list;
        }

        // First start: recipes and skins are taken from the live ObserverHeliSignals.json, prices are not.
        private void ImportRecipes(List<Tier> tiers)
        {
            try
            {
                string file = Path.Combine(Interface.Oxide.ConfigDirectory, OldPlugin + ".json");
                if (!File.Exists(file)) return;
                var old = JObject.Parse(File.ReadAllText(file))["Signals"] as JArray;
                if (old == null || old.Count != 5) return;
                for (int i = 0; i < 5; i++)
                {
                    JToken o = old[i];
                    tiers[i].Skin = (ulong?)o["Skin"] ?? tiers[i].Skin;
                    tiers[i].Workbench = (int?)o["Workbench"] ?? tiers[i].Workbench;
                    tiers[i].Craft = (bool?)o["EnableRecipe"] ?? tiers[i].Craft;
                    if (o["Ingredients"] is JObject) tiers[i].Ingredients = o["Ingredients"].ToObject<Dictionary<string, int>>();
                }
                Puts("Recipes and skins are taken from " + OldPlugin + ".json");
            }
            catch (Exception e) { PrintWarning(OldPlugin + ".json is unreadable, default recipes are used: " + e.Message); }
        }

        private class ShopData
        {
            public long GlobalUntil;
            public Dictionary<ulong, long> PlayerUntil = new Dictionary<ulong, long>();
        }

        private ShopConfig _cfg;
        private ShopData _data;
        private bool _ready;   // tiers are sane
        private bool _standby; // the old plugin is still loaded: it owns the signals and the button

        protected override void LoadDefaultConfig() { _cfg = new ShopConfig(); }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            _ready = false;
            try
            {
                _cfg = Config.ReadObject<ShopConfig>();
                if (_cfg == null) throw new Exception("empty");
            }
            catch (Exception e)
            {
                PrintError("Config is unreadable, the shop is closed and the file is kept: " + e.Message);
                _cfg = new ShopConfig { Tiers = new List<Tier>(), Jackpot = false };
                return;
            }
            if (_cfg.Tiers == null) { _cfg.Tiers = DefaultTiers(); ImportRecipes(_cfg.Tiers); }
            if (_cfg.Bosses == null) _cfg.Bosses = new List<Boss>();
            _cfg.Bosses.RemoveAll(b => b == null || !(b.Gold > 0) || double.IsInfinity(b.Gold) || !(b.Health > 0));
            if (!(_cfg.JackpotChance >= 0 && _cfg.JackpotChance <= 100) || !(_cfg.JackpotMultiplier > 1 && _cfg.JackpotMultiplier <= 100))
            {
                PrintWarning("Jackpot chance or multiplier is out of range, the jackpot is off.");
                _cfg.Jackpot = false;
                CheckTiers();
                return;
            }
            // Nothing must ever be sold for free: one bad tier closes the shop, the file is kept.
            if (CheckTiers()) SaveConfig();
        }

        private bool CheckTiers()
        {
            var skins = new HashSet<ulong>();
            _ready = _cfg.Tiers.Count == 5;
            foreach (Tier t in _cfg.Tiers) if (t == null || string.IsNullOrEmpty(t.Name) || !(t.Price > 0) || double.IsInfinity(t.Price) || t.Skin == 0 || !skins.Add(t.Skin)) _ready = false;
            if (!_ready) PrintError("The shop is closed: config needs 5 tiers, each with a name, a price above 0 and its own skin.");
            return _ready;
        }

        protected override void SaveConfig() { Config.WriteObject(_cfg, true); }

        private void LoadData()
        {
            try { _data = Interface.Oxide.DataFileSystem.ReadObject<ShopData>(Name + "/cooldowns"); }
            catch (Exception e) { PrintWarning("Cooldowns are unreadable: " + e.Message); }
            if (_data == null) _data = new ShopData();
            if (_data.PlayerUntil == null) _data.PlayerUntil = new Dictionary<ulong, long>();
            long now = Unix();
            foreach (ulong id in new List<ulong>(_data.PlayerUntil.Keys)) if (_data.PlayerUntil[id] <= now) _data.PlayerUntil.Remove(id);
        }

        private void SaveData()
        {
            try { Interface.Oxide.DataFileSystem.WriteObject(Name + "/cooldowns", _data); }
            catch (Exception e) { PrintWarning("Cooldowns are not saved: " + e.Message); }
        }

        private static long Unix() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }

        #endregion

        #region Image

        // The approved picture goes into the game's file store on the server, and the button gets it only after that.
        // ImageLibrary is not used: its answer for a picture it does not have yet is "NO IMAGE FOUND".
        // The saved copy oxide/data/ObserverShop/observer-shop-button.png is shown at once, then the URL replaces it if the picture changed.
        private uint _image;
        private string _imageSource = "none";
        private bool _unloaded;

        private string ImageFile { get { return Path.Combine(Interface.Oxide.DataDirectory, Name, "observer-shop-button.png"); } }

        private static bool IsPng(byte[] b) { return b != null && b.Length > 24 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47; }

        private bool StoreImage(byte[] bytes, string source)
        {
            CommunityEntity community = CommunityEntity.ServerInstance;
            if (!IsPng(bytes) || community == null || community.net == null) return false;
            _image = FileStorage.server.StoreByCrc(community.net.ID, FileStorage.Type.png, bytes);
            if (_image == 0) return false;
            _imageSource = source;
            _buttonJson = null;
            return true;
        }

        private void LoadImage()
        {
            _image = 0; _imageSource = "none"; _buttonJson = null;
            try { if (File.Exists(ImageFile)) StoreImage(File.ReadAllBytes(ImageFile), "file"); }
            catch (Exception e) { PrintWarning("Button picture file: " + e.Message); }
            if (!string.IsNullOrEmpty(_cfg.ImageUrl)) ServerMgr.Instance.StartCoroutine(Download(_cfg.ImageUrl));
        }

        private IEnumerator Download(string url)
        {
            for (int i = 0; i < 3 && !_unloaded; i++)
            {
                if (i > 0) yield return new WaitForSeconds(10f);
                using (UnityWebRequest web = UnityWebRequest.Get(url))
                {
                    web.timeout = 20;
                    yield return web.SendWebRequest();
                    if (_unloaded) yield break;
                    if (web.responseCode == 200 && Downloaded(web.downloadHandler.data)) yield break;
                    PrintWarning("Button picture is not loaded, HTTP " + web.responseCode + ", try " + (i + 1) + " of 3: " + url);
                }
            }
        }

        private bool Downloaded(byte[] bytes)
        {
            uint before = _image;
            if (!StoreImage(bytes, "URL")) return false;
            if (_image == before) return true; // the same picture: nothing is redrawn
            try { Directory.CreateDirectory(Path.GetDirectoryName(ImageFile)); File.WriteAllBytes(ImageFile, bytes); }
            catch (Exception e) { PrintWarning("Button picture is not saved: " + e.Message); }
            foreach (BasePlayer p in BasePlayer.activePlayerList) Draw(p);
            Puts("Button picture stored, id " + _image + ", " + bytes.Length + " bytes, button shown to " + _viewers.Count);
            return true;
        }

        #endregion

        #region Button

        private string _buttonJson, _layoutSource = "";
        private string _color, _anchorMin, _anchorMax, _min, _max;
        private readonly HashSet<ulong> _viewers = new HashSet<ulong>();

        private void ReadLayout()
        {
            _color = _cfg.Color; _anchorMin = "0.5 0.0"; _anchorMax = "0.5 0.0";
            string min = _cfg.OffsetsMin, max = _cfg.OffsetsMax;
            _layoutSource = "own config";
            if (_cfg.CopyBackpacks)
            {
                try
                {
                    string file = Path.Combine(Interface.Oxide.ConfigDirectory, "Backpacks.json");
                    if (File.Exists(file))
                    {
                        JToken gui = JObject.Parse(File.ReadAllText(file))["GUI Button"];
                        JToken pos = gui == null ? null : gui["GUI Button Position"];
                        string cMin = pos == null ? null : (string)pos["Offsets Min"], cMax = pos == null ? null : (string)pos["Offsets Max"];
                        float a, b;
                        if (Pair(cMin, out a, out b) && Pair(cMax, out a, out b))
                        {
                            min = cMin; max = cMax;
                            _color = (string)gui["Background Color"] ?? _color;
                            _anchorMin = (string)pos["Anchors Min"] ?? _anchorMin;
                            _anchorMax = (string)pos["Anchors Max"] ?? _anchorMax;
                            _layoutSource = "Backpacks.json";
                        }
                    }
                }
                catch (Exception e) { PrintWarning("Backpacks.json is unreadable, own layout is used: " + e.Message); }
            }
            _min = "249 18"; _max = "309 78";
            _buttonJson = null;
        }

        private static bool Pair(string s, out float x, out float y)
        {
            x = y = 0;
            if (string.IsNullOrEmpty(s)) return false;
            string[] p = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return p.Length == 2 && float.TryParse(p[0], NumberStyles.Float, Inv, out x) && float.TryParse(p[1], NumberStyles.Float, Inv, out y);
        }

        private static string Shift(string s, string fallback)
        {
            float x, y;
            if (!Pair(s, out x, out y)) Pair(fallback, out x, out y);
            return (x + SlotStep).ToString("0.###", Inv) + " " + y.ToString("0.###", Inv);
        }

        private string ButtonJson()
        {
            var ui = new CuiElementContainer();
            ui.Add(new CuiElement { Name = ButtonName, DestroyUi = ButtonName, Parent = "Hud.Menu", Components = { new CuiRawImageComponent { Color = _color, Sprite = BackgroundSprite }, new CuiRectTransformComponent { AnchorMin = _anchorMin, AnchorMax = _anchorMax, OffsetMin = _min, OffsetMax = _max } } });
            // Without the approved picture the same grey slot still says SHOP and works: never a broken image, never a dead button.
            if (_image != 0) ui.Add(new CuiElement { Parent = ButtonName, Components = { new CuiRawImageComponent { Png = _image.ToString(Inv) }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" } } });
            ui.Add(new CuiElement { Parent = ButtonName, Components = { new CuiTextComponent { Text = "SHOP", FontSize = _image == 0 ? 14 : 9, Align = _image == 0 ? TextAnchor.MiddleCenter : TextAnchor.LowerRight, Color = "1 1 1 0.9" }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1", OffsetMin = "2 1", OffsetMax = "-3 0" } } });
            ui.Add(new CuiElement { Parent = ButtonName, Components = { new CuiButtonComponent { Command = "observershop.open", Color = "0 0 0 0" }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" } } });
            return ui.ToJson();
        }

        private void Draw(BasePlayer player)
        {
            if (_standby || player == null || player.IsNpc || !player.IsConnected || !player.IsAlive() || player.IsSleeping()) return;
            if (_buttonJson == null) _buttonJson = ButtonJson();
            _viewers.Add(player.userID);
            CuiHelper.AddUi(player, _buttonJson);
        }

        private void Erase(BasePlayer player)
        {
            if (player != null && _viewers.Remove(player.userID)) CuiHelper.DestroyUi(player, ButtonName);
        }

        #endregion

        #region Hooks (the button is redrawn at the same moments as Backpacks)

        private void Init()
        {
            permission.RegisterPermission(Bypass, this);
            LoadData(); // here, because the game can call hooks before OnServerInitialized
        }

        private void OnServerInitialized()
        {
            _standby = plugins.Find(OldPlugin) != null;
            ReadLayout();
            LoadImage();
            timer.Every(0.25f, PollFlights);
            foreach (BasePlayer p in BasePlayer.activePlayerList) { if (!_standby) CuiHelper.DestroyUi(p, OldButton); Draw(p); }
            Puts("Shop ready: " + (_ready ? _cfg.Tiers.Count : 0) + " tiers, jackpot " + (_cfg.Jackpot ? Gold(_cfg.JackpotChance) + " % x" + Gold(_cfg.JackpotMultiplier) : "OFF") + ", picture " + _imageSource + ", button " + _min + " -> " + _max + " from " + _layoutSource + ", Economics " + (Economics != null ? "OK" : "NOT LOADED") + ", ObserverBosses " + (ObserverBosses != null ? "OK" : "NOT LOADED"));
            if (_standby) PrintWarning("STANDBY: " + OldPlugin + " is still loaded and owns the button and the signals. Unload it, this plugin takes over by itself.");
        }

        private void OnPluginUnloaded(Plugin plugin)
        {
            if (!_standby || plugin == null || plugin.Name != OldPlugin) return;
            _standby = false;
            foreach (BasePlayer p in BasePlayer.activePlayerList) { CuiHelper.DestroyUi(p, OldButton); Draw(p); } // the old plugin leaves its button behind
            Puts("ACTIVE: " + OldPlugin + " is unloaded, button and signals are taken over");
        }

        private void OnPluginLoaded(Plugin plugin)
        {
            if (_standby || plugin == null || plugin.Name != OldPlugin) return;
            _standby = true;
            foreach (BasePlayer p in BasePlayer.activePlayerList) { Erase(p); CloseMenu(p); }
            PrintWarning("STANDBY: " + OldPlugin + " was loaded again");
        }

        private void Unload()
        {
            _unloaded = true;
            foreach (ulong id in new List<ulong>(_flights.Keys)) FinishFlight(id, false, "plugin unloaded");
            foreach (SupplySignal s in _thrown) if (s != null && !s.IsDestroyed) s.Kill();
            foreach (BaseEntity e in _smokes) if (e != null && !e.IsDestroyed) e.Kill();
            foreach (BasePlayer p in BasePlayer.activePlayerList) { Erase(p); CloseMenu(p); HideLabel(p); }
            if (_data != null) SaveData();
        }

        private void OnPlayerConnected(BasePlayer player) { Draw(player); }
        private void OnPlayerRespawned(BasePlayer player) { Draw(player); }
        private void OnPlayerSleepEnded(BasePlayer player) { Draw(player); }
        private void OnPlayerSleep(BasePlayer player) { Erase(player); CloseMenu(player); }
        private void OnEntityDeath(BasePlayer player, HitInfo info) { Erase(player); CloseMenu(player); }
        private void OnNpcConversationStart(NPCTalking npc, BasePlayer player, ConversationData data) { Erase(player); CloseMenu(player); }
        private void OnNpcConversationEnded(NPCTalking npc, BasePlayer player) { Draw(player); }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            _viewers.Remove(player.userID); _menus.Remove(player.userID); _labeled.Remove(player.userID);
        }

        private void OnEntityKill(PatrolHelicopter heli)
        {
            if (heli != null && heli.net != null) _bosses.Remove(heli.net.ID.Value); // it flew away or was removed: no kill, no roll
        }

        #endregion

        #region Menu: own interface over the inventory

        private class Menu { public string Page; public int Level; public string Note; public float OpenedAt; }

        private readonly Dictionary<ulong, Menu> _menus = new Dictionary<ulong, Menu>();
        private const float Ring = 145f, TileW = 150f, TileH = 112f;

        [ConsoleCommand("observershop.open")]
        private void CmdOpen(ConsoleSystem.Arg arg) { BasePlayer p = arg.Player(); if (p != null) Open(p, "button"); }

        [ConsoleCommand("observermenu.open")] // players have it on a key since ObserverHeliSignals
        private void CmdKey(ConsoleSystem.Arg arg) { BasePlayer p = arg.Player(); if (p != null) Open(p, "key"); }

        [ChatCommand("shop")]
        private void ChatShop(BasePlayer player, string command, string[] args) { Open(player, "/shop"); }

        [ChatCommand("observermenu")]
        private void ChatMenu(BasePlayer player, string command, string[] args) { Open(player, "/observermenu"); }

        private static bool Awake(BasePlayer p) { return p != null && !p.IsNpc && p.IsConnected && p.IsAlive() && !p.IsSleeping(); }

        private void Open(BasePlayer player, string from)
        {
            if (_standby || !Awake(player)) return;
            Menu m;
            // A double click must not draw the menu twice. A click much later means the player really has no menu.
            if (_menus.TryGetValue(player.userID, out m) && Time.realtimeSinceStartup - m.OpenedAt < 1f) return;
            _menus[player.userID] = m = new Menu { Page = "home", OpenedAt = Time.realtimeSinceStartup };
            var ui = new CuiElementContainer();
            ui.Add(new CuiElement { Name = MenuName, DestroyUi = MenuName, Parent = "Overlay", Components = { new CuiImageComponent { Color = "0.05 0.05 0.05 0.88" }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" }, new CuiNeedsCursorComponent() } });
            ui.Add(new CuiElement { Parent = MenuName, Components = { new CuiButtonComponent { Command = "observershop.close", Close = MenuName, Color = "0 0 0 0" }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" } } });
            Body(ui, player, m);
            CuiHelper.AddUi(player, ui);
            Puts("MENU OPEN " + player.UserIDString + " by " + from);
        }

        private void CloseMenu(BasePlayer player)
        {
            if (player != null && _menus.Remove(player.userID)) CuiHelper.DestroyUi(player, MenuName);
        }

        [ConsoleCommand("observershop.close")]
        private void CmdClose(ConsoleSystem.Arg arg) { CloseMenu(arg.Player()); }

        [ConsoleCommand("observershop.page")]
        private void CmdPage(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            Menu m;
            if (_standby || !Awake(player) || !_menus.TryGetValue(player.userID, out m)) return;
            string page = arg.GetString(0);
            int level = arg.GetInt(1);
            if ((page != "home" && page != "heli" && page != "craft") || level < 0 || level > 5) return;
            m.Page = page; m.Level = level; m.Note = null;
            Refresh(player, m);
        }

        // Only the body is replaced. The background and the cursor stay, so changing pages does not blink.
        private void Refresh(BasePlayer player, Menu m)
        {
            var ui = new CuiElementContainer();
            Body(ui, player, m);
            CuiHelper.AddUi(player, ui);
        }

        private void Body(CuiElementContainer ui, BasePlayer player, Menu m)
        {
            ui.Add(new CuiElement { Name = BodyName, DestroyUi = BodyName, Parent = MenuName, Components = { new CuiImageComponent { Color = "0 0 0 0" }, new CuiRectTransformComponent { AnchorMin = "0.5 0.5", AnchorMax = "0.5 0.5" } } });
            bool home = m.Page == "home", buy = m.Page == "heli";
            string gold = Economics == null ? "WALLET OFFLINE" : "YOU HAVE " + Gold(Balance(player)) + " GOLD";
            ui.Add(new CuiElement { Parent = BodyName, Components = { new CuiRawImageComponent { Url = "https://raw.githubusercontent.com/CodeSnikLab/CodeSnikLab-OBSERVER-Assets/main/shop/pie-ring.png" }, Rect(0, 0, 430, 430) } });
            Text(ui, 0, 322, 500, 30, home ? "OBSERVER SHOP" : buy ? "HELICOPTER" : "SPECIAL CRAFTING", 22, "1 1 1 1");
            Text(ui, 0, 298, 500, 20, gold, 13, "1 0.82 0.3 1");
            if (home)
            {
                Slot(ui, 0, 4, "Helicopter", "Call a boss for gold", "assets/icons/target.png", "1 0.82 0.3 1", "observershop.page heli", false);
                Slot(ui, 1, 4, "Special Crafting", "Craft a heli signal", "assets/icons/device_add.png", "1 0.82 0.3 1", "observershop.page craft", false);
                Slot(ui, 2, 4, "Teleportation", "Coming soon", "assets/icons/player_assist.png", "1 1 1 0.3", "", false);
                Slot(ui, 3, 4, "Services", "Coming soon", "assets/icons/authorize.png", "1 1 1 0.3", "", false);
                if (_image != 0) ui.Add(new CuiElement { Parent = BodyName, Components = { new CuiRawImageComponent { Png = _image.ToString(Inv) }, Rect(0, 0, 96, 96) } });
            }
            else
            {
                for (int i = 1; i <= _cfg.Tiers.Count && _ready; i++)
                {
                    Tier t = _cfg.Tiers[i - 1];
                    bool off = Closed(player, t, i, buy) != null;
                    Slot(ui, i - 1, 5, Short(t), buy ? Gold(t.Price) + " GOLD" : "Workbench " + t.Workbench.ToString(Inv), "assets/icons/target.png", off ? "1 1 1 0.3" : t.Color, "observershop.page " + m.Page + " " + i.ToString(Inv), m.Level == i);
                }
                Center(ui, player, m, buy);
                Push(ui, -80, -300, 140, 34, "BACK", "0.35 0.35 0.35 0.9", "observershop.page home", null);
            }
            Push(ui, home ? 0 : 80, -300, 140, 34, "CLOSE", "0.55 0.2 0.16 0.95", "observershop.close", MenuName);
        }

        private void Center(CuiElementContainer ui, BasePlayer player, Menu m, bool buy)
        {
            ui.Add(new CuiElement { Parent = BodyName, Components = { new CuiRawImageComponent { Color = "0 0 0 0.35", Sprite = BackgroundSprite }, Rect(0, 3, 204, 182) } }); // a click here must not close the menu
            if (!_ready) { Text(ui, 0, 0, 200, 60, "The shop is closed", 15, "1 0.5 0.4 1"); return; }
            if (m.Level == 0) { Text(ui, 0, 10, 200, 60, "Choose a level", 16, "1 1 1 0.8"); return; }
            Tier t = _cfg.Tiers[m.Level - 1];
            string why = Closed(player, t, m.Level, buy);
            Text(ui, 0, 76, 200, 24, Short(t), 18, t.Color);
            Text(ui, 0, 32, 200, 62, buy ? "You get a signal. Throw it: colored smoke marks the spot and the helicopter comes." : Recipe(t), 12, "1 1 1 0.85");
            if (why == null) Push(ui, 0, -26, 180, 40, buy ? "BUY  " + Gold(t.Price) + " GOLD" : "CRAFT", "0.28 0.5 0.2 1", (buy ? "observershop.buy " : "observershop.craft ") + m.Level.ToString(Inv), null);
            else Text(ui, 0, -26, 200, 40, why, 13, "1 0.55 0.4 1");
            if (m.Note != null) Text(ui, 0, -66, 200, 34, m.Note, 12, "0.6 1 0.5 1");
        }

        private static string Short(Tier t) { return t.Name.Replace("Heli Signal ", ""); }

        private static string Recipe(Tier t)
        {
            var sb = new StringBuilder("Workbench ").Append(t.Workbench);
            if (t.Ingredients != null) foreach (var kv in t.Ingredients)
            {
                ItemDefinition d = ItemManager.FindItemDefinition(kv.Key);
                sb.Append('\n').Append(d == null ? kv.Key : d.displayName.english).Append(" x").Append(kv.Value);
            }
            return sb.ToString();
        }

        // Places n tiles on a circle, the first one on top, clockwise.
        private static void Slot(CuiElementContainer ui, int i, int n, string title, string detail, string icon, string color, string command, bool selected)
        {
            double a = Math.PI * 2 * i / n;
            float x = (float)Math.Round(Math.Sin(a) * Ring), y = (float)Math.Round(Math.Cos(a) * Ring);
            string name = "ObserverShopTile" + i.ToString(Inv);
            ui.Add(new CuiElement { Name = name, Parent = BodyName, Components = { new CuiRawImageComponent { Color = selected ? "1 0.82 0.3 0.25" : "0 0 0 0", Sprite = BackgroundSprite }, Rect(x, y, TileW, TileH) } });
            string dim = command == "" ? "1 1 1 0.4" : "1 1 1 1";
            ui.Add(new CuiElement { Parent = name, Components = { new CuiImageComponent { Color = color, Sprite = icon }, Rect(0, 22, 44, 44) } });
            ui.Add(new CuiElement { Parent = name, Components = { new CuiTextComponent { Text = title, FontSize = 15, Align = TextAnchor.MiddleCenter, Color = dim }, Rect(0, -17, TileW - 6, 22) } });
            ui.Add(new CuiElement { Parent = name, Components = { new CuiTextComponent { Text = detail, FontSize = 12, Align = TextAnchor.MiddleCenter, Color = command == "" ? "1 1 1 0.3" : "1 0.82 0.3 1" }, Rect(0, -38, TileW - 6, 18) } });
            if (command != "") ui.Add(new CuiElement { Parent = name, Components = { new CuiButtonComponent { Command = command, Color = "0 0 0 0" }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" } } });
        }

        private static CuiRectTransformComponent Rect(float x, float y, float w, float h)
        {
            return new CuiRectTransformComponent { AnchorMin = "0.5 0.5", AnchorMax = "0.5 0.5", OffsetMin = (x - w / 2).ToString("0.#", Inv) + " " + (y - h / 2).ToString("0.#", Inv), OffsetMax = (x + w / 2).ToString("0.#", Inv) + " " + (y + h / 2).ToString("0.#", Inv) };
        }

        private static void Text(CuiElementContainer ui, float x, float y, float w, float h, string text, int size, string color)
        {
            ui.Add(new CuiElement { Parent = BodyName, Components = { new CuiTextComponent { Text = text, FontSize = size, Align = TextAnchor.MiddleCenter, Color = color }, Rect(x, y, w, h) } });
        }

        private static void Push(CuiElementContainer ui, float x, float y, float w, float h, string text, string color, string command, string close)
        {
            string name = "ObserverShop" + text.Split(' ')[0];
            ui.Add(new CuiElement { Name = name, Parent = BodyName, Components = { new CuiButtonComponent { Command = command, Close = close, Color = color }, Rect(x, y, w, h) } });
            ui.Add(new CuiElement { Parent = name, Components = { new CuiTextComponent { Text = text, FontSize = 15, Align = TextAnchor.MiddleCenter, Color = "1 1 1 1" }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" } } });
        }

        private static string Gold(double v) { return v.ToString("0.##", Inv); }

        #endregion

        #region Buying and crafting signals

        private double Balance(BasePlayer player)
        {
            object r = Economics == null ? null : Economics.Call("Balance", player.UserIDString);
            return r is double ? (double)r : 0;
        }

        // Why this tier cannot be bought or crafted now, null when it can.
        private string Closed(BasePlayer player, Tier t, int level, bool buy)
        {
            if (!Available(level)) return "This level is closed now";
            if (buy)
            {
                if (!t.Buy) return "Not for sale";
                if (Economics == null) return "Wallet is offline";
                return Balance(player) < t.Price ? "Not enough gold" : null;
            }
            if (!t.Craft || t.Ingredients == null || t.Ingredients.Count == 0) return "No recipe";
            if (player.currentCraftLevel < t.Workbench) return "Stand near workbench " + t.Workbench.ToString(Inv);
            foreach (var kv in t.Ingredients)
            {
                ItemDefinition d = ItemManager.FindItemDefinition(kv.Key);
                if (d == null || kv.Key == Signal || kv.Value <= 0) return "Recipe is broken";
                if (player.inventory.GetAmount(d.itemid) < kv.Value) return "Not enough " + d.displayName.english;
            }
            return null;
        }

        [ConsoleCommand("observershop.buy")]
        private void CmdBuy(ConsoleSystem.Arg arg) { Deal(arg.Player(), arg.GetInt(0), true); }

        [ConsoleCommand("observershop.craft")]
        private void CmdCraft(ConsoleSystem.Arg arg) { Deal(arg.Player(), arg.GetInt(0), false); }

        [ChatCommand("helisignal")]
        private void ChatSignal(BasePlayer player, string command, string[] args)
        {
            int level;
            bool buy = args.Length == 2 && args[0].ToLowerInvariant() == "buy", craft = args.Length == 2 && args[0].ToLowerInvariant() == "craft";
            if ((!buy && !craft) || !int.TryParse(args[1], out level)) { SendReply(player, "Usage: /helisignal craft|buy <1-5>"); return; }
            Deal(player, level, buy);
        }

        private readonly Dictionary<ulong, float> _dealt = new Dictionary<ulong, float>();

        private void Deal(BasePlayer player, int level, bool buy)
        {
            // Any player can type these commands, so everything is checked again here.
            if (_standby || !_ready || !Awake(player) || level < 1 || level > 5) return;
            float last;
            if (_dealt.TryGetValue(player.userID, out last) && Time.realtimeSinceStartup - last < 0.7f) return; // a double click is one purchase
            Tier t = _cfg.Tiers[level - 1];
            string why = Closed(player, t, level, buy);
            string note = null;
            if (why == null)
            {
                Item signal = CreateSignal(t);
                if (signal == null) why = "Rust did not create the signal, nothing was taken";
                else
                {
                    why = buy ? Pay(player, t) : TakeIngredients(player, t);
                    if (why != null) signal.Remove();
                    else
                    {
                        _dealt[player.userID] = Time.realtimeSinceStartup;
                        bool dropped = !Give(player, signal);
                        note = (buy ? "Purchased" : "Crafted") + (dropped ? ". Inventory is full: it is on the ground" : ". It is in your inventory");
                        Log(player, t, buy ? "SOLD" : "CRAFTED");
                    }
                }
            }
            Menu m;
            if (_menus.TryGetValue(player.userID, out m)) { m.Note = note; Refresh(player, m); }
            SendReply(player, note == null ? why : t.Name + ": " + note + (buy ? ". Paid " + Gold(t.Price) + " gold, left " + Gold(Balance(player)) : ""));
        }

        private string Pay(BasePlayer player, Tier t)
        {
            object paid = Economics.Call("Withdraw", player.UserIDString, t.Price);
            return paid is bool && (bool)paid ? null : "Payment failed, no gold was taken";
        }

        private string TakeIngredients(BasePlayer player, Tier t)
        {
            var taken = new List<Item>();
            foreach (var kv in t.Ingredients)
            {
                if (player.inventory.Take(taken, ItemManager.FindItemDefinition(kv.Key).itemid, kv.Value) == kv.Value) continue;
                foreach (Item i in taken) Give(player, i);
                return "Crafting cancelled, ingredients are back";
            }
            foreach (Item i in taken) i.Remove();
            return null;
        }

        private static Item CreateSignal(Tier t)
        {
            Item i = ItemManager.CreateByName(Signal, 1, t.Skin);
            if (i != null) { i.name = t.Name; i.MarkDirty(); }
            return i;
        }

        // True when it went into the inventory, false when it was dropped at the feet.
        private static bool Give(BasePlayer p, Item i) { return Give(p, i, p.transform.position); }

        private static bool Give(BasePlayer p, Item i, Vector3 fallback)
        {
            if (p != null && p.IsConnected && p.IsAlive() && (i.MoveToContainer(p.inventory.containerMain) || i.MoveToContainer(p.inventory.containerBelt))) return true;
            i.Drop(fallback, new Vector3());
            return false;
        }

        private void Log(BasePlayer player, Tier t, string what)
        {
            string text = what + " " + t.Name + ", " + Gold(t.Price) + " gold, " + player.UserIDString;
            Puts(text);
            LogToFile("sales", "[" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv) + "] " + text, this);
        }

        #endregion

        #region Thrown signal, flight, cooldowns

        private class Flight
        {
            public BasePlayer Player; public PatrolHelicopter Heli; public int Level, Shown = -1; public Vector3 Target; public float Start; public bool Test, Downed;
        }

        private readonly Dictionary<ulong, Flight> _flights = new Dictionary<ulong, Flight>();
        private readonly HashSet<SupplySignal> _thrown = new HashSet<SupplySignal>();

        private int LevelOf(ulong skin)
        {
            if (_ready && skin != 0) for (int i = 0; i < _cfg.Tiers.Count; i++) if (_cfg.Tiers[i].Skin == skin) return i + 1;
            return 0;
        }

        private bool Available(int level)
        {
            object r = ObserverBosses == null ? null : ObserverBosses.Call("CanCallHelicopter", level);
            return r is bool && (bool)r;
        }

        private void OnExplosiveThrown(BasePlayer p, SupplySignal signal, ThrownWeapon weapon) { Thrown(p, signal, weapon); }
        private void OnExplosiveDropped(BasePlayer p, SupplySignal signal, ThrownWeapon weapon) { Thrown(p, signal, weapon); }

        private void Thrown(BasePlayer p, SupplySignal signal, ThrownWeapon weapon)
        {
            if (_standby || signal == null) return;
            Item item = weapon == null ? null : weapon.GetItem();
            int level = LevelOf(item == null ? signal.skinID : item.skin);
            if (level == 0 || !_thrown.Add(signal)) return;
            signal.CancelInvoke(signal.Explode); // no supply plane
            Vector3 at = signal.transform.position;
            NextTick(() =>
            {
                string why = Refusal(p, level);
                if (why == null && !StartFlight(p.userID, p, level, at, false)) why = "the helicopter could not take off";
                if (why != null)
                {
                    Vanish(signal);
                    Item back = CreateSignal(_cfg.Tiers[level - 1]);
                    if (back != null) Give(p, back, at);
                    if (p != null && p.IsConnected) SendReply(p, "Call refused: " + why + ". Your signal is back.");
                    return;
                }
                // Let it fly and land, then the smoke rises from that place.
                timer.Once(1.5f, () =>
                {
                    bool alive = signal != null && !signal.IsDestroyed;
                    if (alive)
                    {
                        // The game's own smoke column, without the supply plane that Explode would call.
                        signal.SendNetworkUpdateImmediate();
                        timer.Once(Math.Max(5f, _cfg.SmokeSeconds), () => Vanish(signal));
                    }
                    else _thrown.Remove(signal);
                    ShowSmoke(level, alive ? signal.transform.position : at, _cfg.SmokeSeconds, !alive);
                });
            });
        }

        private void Vanish(SupplySignal signal)
        {
            _thrown.Remove(signal);
            if (signal != null && !signal.IsDestroyed) signal.Kill();
        }

        private string Refusal(BasePlayer p, int level)
        {
            if (p == null || !p.IsConnected) return "player is not available";
            bool bypass = permission.UserHasPermission(p.UserIDString, Bypass) || permission.UserHasPermission(p.UserIDString, OldBypass);
            if (_flights.ContainsKey(p.userID)) return "your helicopter is still on its way";
            if (!bypass)
            {
                foreach (Flight f in _flights.Values) if (!f.Test) return "another helicopter is on its way";
                long now = Unix(), until;
                if (_data.PlayerUntil.TryGetValue(p.userID, out until) && until > now) return "your next call in " + Left(until - now);
                if (_data.GlobalUntil > now) return "airspace is busy, try in " + Left(_data.GlobalUntil - now);
            }
            if (ObserverBosses == null) return "helicopters are offline";
            return Available(level) ? null : "this level is closed now or too many helicopters are in the air";
        }

        private static string Left(long s) { return s >= 60 ? (s / 60).ToString(Inv) + "m " + (s % 60).ToString("00", Inv) + "s" : s.ToString(Inv) + "s"; }

        private bool StartFlight(ulong id, BasePlayer player, int level, Vector3 target, bool test)
        {
            var heli = ObserverBosses == null ? null : ObserverBosses.Call("SpawnSignalHelicopter", level, target, 0f) as PatrolHelicopter;
            if (heli == null || heli.IsDestroyed) return false;
            _flights[id] = new Flight { Player = player, Heli = heli, Level = level, Target = target, Start = Time.realtimeSinceStartup, Test = test };
            Puts("CALL tier " + level + " by " + id.ToString(Inv) + (test ? ", TEST" : ""));
            return true;
        }

        private void PollFlights()
        {
            if (_flights.Count == 0) return;
            foreach (ulong id in new List<ulong>(_flights.Keys))
            {
                Flight f = _flights[id];
                if (f.Downed) { FinishFlight(id, true, "shot down on the way"); continue; }
                if (f.Heli == null || f.Heli.IsDestroyed) { FinishFlight(id, false, "helicopter is gone"); continue; }
                Vector3 h = f.Heli.transform.position;
                float dx = h.x - f.Target.x, dz = h.z - f.Target.z, distance = (float)Math.Sqrt(dx * dx + dz * dz);
                if (distance <= _cfg.ArrivalRadius) { FinishFlight(id, true, "arrived"); continue; }
                // It is busy fighting somewhere on the way: the call counts, the helicopter stays, others can call theirs.
                if (Time.realtimeSinceStartup - f.Start >= _cfg.LongestFlight) { FinishFlight(id, true, "late, " + distance.ToString("0", Inv) + " m left"); continue; }
                int hundreds = (int)Math.Ceiling(distance / 100f);
                if (hundreds == f.Shown) continue;
                f.Shown = hundreds;
                Countdown(f.Player, "Helicopter inbound: " + (hundreds * 100).ToString(Inv) + " m", _cfg.Tiers[f.Level - 1].Color);
            }
        }

        private void FinishFlight(ulong id, bool used, string how)
        {
            Flight f;
            if (!_flights.TryGetValue(id, out f)) return;
            _flights.Remove(id);
            Countdown(f.Player, null, null);
            Puts("FLIGHT tier " + f.Level + " " + how + " in " + (Time.realtimeSinceStartup - f.Start).ToString("0.0", Inv) + "s" + (f.Test ? ", TEST" : ""));
            if ((!used || f.Test) && f.Heli != null && !f.Heli.IsDestroyed) f.Heli.Kill();
            if (f.Test) return;
            if (used)
            {
                long now = Unix();
                _data.PlayerUntil[id] = now + Math.Max(0, _cfg.PlayerCooldown);
                _data.GlobalUntil = now + Math.Max(0, _cfg.GlobalCooldown);
                SaveData();
            }
            else
            {
                Item back = CreateSignal(_cfg.Tiers[f.Level - 1]);
                if (back != null) Give(f.Player, back, f.Target);
            }
            if (f.Player != null && f.Player.IsConnected) SendReply(f.Player, !used ? "The call was cancelled. Your signal is back." : f.Downed ? "The helicopter was shot down on its way." : "The helicopter is here.");
        }

        private static void Countdown(BasePlayer player, string text, string color)
        {
            if (player == null || !player.IsConnected) return;
            if (text == null) { CuiHelper.DestroyUi(player, CountdownName); return; }
            Hud(player, CountdownName, text, 17, color, "0.5 0.8", "-200 0", "200 25");
        }

        private static void Hud(BasePlayer player, string name, string text, int size, string color, string anchor, string min, string max)
        {
            var ui = new CuiElementContainer();
            ui.Add(new CuiElement { Name = name, DestroyUi = name, Parent = "Hud", Components = { new CuiTextComponent { Text = text, FontSize = size, Align = TextAnchor.MiddleCenter, Color = color }, new CuiRectTransformComponent { AnchorMin = anchor, AnchorMax = anchor, OffsetMin = min, OffsetMax = max } } });
            CuiHelper.AddUi(player, ui);
        }

        // Name of the signal in the hand, in the colour of its smoke
        private readonly HashSet<ulong> _labeled = new HashSet<ulong>();

        private void OnActiveItemChanged(BasePlayer player, Item previous, Item current)
        {
            if (player == null || player.IsNpc || !player.IsConnected) return;
            int level = _standby || current == null || current.info == null || current.info.shortname != Signal ? 0 : LevelOf(current.skin);
            if (level == 0) { HideLabel(player); return; }
            _labeled.Add(player.userID);
            Hud(player, LabelName, _cfg.Tiers[level - 1].Name, 14, _cfg.Tiers[level - 1].Color, "0.5 0", "-170 90", "170 112");
        }

        private void HideLabel(BasePlayer player) { if (player != null && _labeled.Remove(player.userID)) CuiHelper.DestroyUi(player, LabelName); }

        #endregion

        #region Tier smoke (from ObserverHeliSmoke 1.0.0 by Muza): the game has no colored smoke, so the colour is a firework inside the column

        private readonly HashSet<BaseEntity> _smokes = new HashSet<BaseEntity>();

        private bool ShowSmoke(int level, Vector3 place, float seconds, bool column)
        {
            seconds = Math.Max(5f, Math.Min(600f, seconds));
            if (column) Effect.server.Run("assets/bundled/prefabs/fx/smoke_signal_full.prefab", place, new Vector3(0f, 1f, 0f));
            BaseEntity entity = GameManager.server.CreateEntity(_cfg.Tiers[level - 1].Smoke, place, new Quaternion(0f, 0f, 0f, 1f), true);
            var firework = entity as BaseFirework;
            if (firework == null)
            {
                if (entity != null) entity.Kill();
                PrintWarning("SMOKE tier " + level + ": no such firework, " + _cfg.Tiers[level - 1].Smoke);
                return false;
            }
            firework.enableSaving = false;
            firework.fuseLength = 0f;
            firework.activityLength = seconds;
            // Candles and mortars ignore activityLength: they stop after maxRepeats shots (12 by default).
            var repeating = firework as RepeatingFirework;
            if (repeating != null) repeating.maxRepeats = (int)Math.Ceiling(seconds / Math.Max(0.1f, repeating.timeBetweenRepeats));
            firework.Spawn();
            firework.pickup.enabled = false; // nobody takes it home
            firework.Ignite(place);
            _smokes.Add(firework);
            timer.Once(seconds, () => { _smokes.Remove(firework); if (firework != null && !firework.IsDestroyed) firework.Kill(); });
            Puts("SMOKE tier " + level + " for " + seconds.ToString("0", Inv) + "s");
            return true;
        }

        #endregion

        #region Jackpot: one roll per boss, all gold of the fight x10

        // ObserverGold goes on paying its usual gold for the kill and the crates. On a win this adds the missing part
        // once: gold of the whole fight x (multiplier - 1). Usual 3 + bonus 27 = 30. Loot and crates are not touched.
        private class BossFight
        {
            public Boss Boss;
            public readonly Dictionary<ulong, double> Damage = new Dictionary<ulong, double>();
        }

        private readonly Dictionary<ulong, BossFight> _bosses = new Dictionary<ulong, BossFight>();
        private readonly System.Random _dice = new System.Random();

        private void OnEntityTakeDamage(PatrolHelicopter boss, HitInfo info) { Hit(boss, "helicopter", info); }
        private void OnEntityTakeDamage(BradleyAPC boss, HitInfo info) { Hit(boss, "bradley", info); }
        private void OnEntityDeath(PatrolHelicopter boss, HitInfo info) { Fallen(boss); }
        private void OnEntityDeath(BradleyAPC boss, HitInfo info) { Fallen(boss); }
        private void OnEntityKill(BradleyAPC boss) { if (boss != null && boss.net != null) _bosses.Remove(boss.net.ID.Value); }

        private void Hit(BaseCombatEntity boss, string type, HitInfo info)
        {
            if (!_cfg.Jackpot || boss == null || boss.net == null || info == null || info.damageTypes == null) return;
            BasePlayer player = info.InitiatorPlayer;
            if (player == null || player.IsNpc) return;
            BossFight f;
            if (!_bosses.TryGetValue(boss.net.ID.Value, out f))
            {
                Boss b = FindBoss(type, boss.MaxHealth());
                if (b == null) return; // an ordinary helicopter or tank
                _bosses[boss.net.ID.Value] = f = new BossFight { Boss = b };
            }
            // A shot-down helicopter gets a million health while it falls: hits on the falling wreck do not count.
            if (boss.health > f.Boss.Health * 1.5f) return;
            double d = Math.Min(info.damageTypes.Total(), boss.health), was;
            if (!(d > 0)) return;
            f.Damage.TryGetValue(player.userID, out was);
            f.Damage[player.userID] = was + d;
        }

        private Boss FindBoss(string type, float health)
        {
            foreach (Boss b in _cfg.Bosses) if (string.Equals(b.Type, type, StringComparison.OrdinalIgnoreCase) && Math.Abs(b.Health - health) < 1f) return b;
            return null;
        }

        private void Fallen(BaseCombatEntity boss)
        {
            if (boss == null || boss.net == null) return;
            foreach (Flight flight in _flights.Values) if (flight.Heli == boss) flight.Downed = true;
            BossFight f;
            if (!_bosses.TryGetValue(boss.net.ID.Value, out f)) return;
            _bosses.Remove(boss.net.ID.Value); // first, so a second death call cannot roll again
            ulong winner = 0; double best = 0;
            foreach (var kv in f.Damage) if (kv.Value > best) { best = kv.Value; winner = kv.Key; }
            if (winner == 0) return;
            double roll = _dice.NextDouble() * 100;
            string head = "JACKPOT roll " + roll.ToString("0.000", Inv) + " of " + Gold(_cfg.JackpotChance) + ", " + f.Boss.Name + ", " + winner.ToString(Inv);
            if (!Wins(roll)) { Jackpot(head + ": no"); return; }
            double bonus = Bonus(f.Boss);
            object paid = Economics == null ? null : Economics.Call("Deposit", winner.ToString(Inv), bonus);
            if (!(paid is bool) || !(bool)paid) { PrintError(head + ": WON " + Gold(bonus) + " gold but the wallet refused"); Jackpot(head + ": WON " + Gold(bonus) + " NOT PAID"); return; }
            Jackpot(head + ": WON, bonus " + Gold(bonus) + ", whole fight " + Gold(f.Boss.Gold * _cfg.JackpotMultiplier));
            PrintToChat("JACKPOT x" + Gold(_cfg.JackpotMultiplier) + " GOLD! " + f.Boss.Name + ": +" + Gold(bonus) + " bonus gold");
        }

        private bool Wins(double roll) { return roll < _cfg.JackpotChance; }
        private double Bonus(Boss b) { return b.Gold * (_cfg.JackpotMultiplier - 1); }

        private void Jackpot(string text)
        {
            Puts(text);
            LogToFile("jackpot", "[" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv) + "] " + text, this);
        }

        // Rolls the same dice with the same rule, pays nobody and says nothing in chat.
        [ConsoleCommand("observershop.jackpottest")]
        private void CmdJackpotTest(ConsoleSystem.Arg arg)
        {
            if (!Allowed(arg)) return;
            int n = Math.Max(1, Math.Min(1000000, arg.GetInt(0) == 0 ? 100000 : arg.GetInt(0))), won = 0;
            for (int i = 0; i < n; i++) if (Wins(_dice.NextDouble() * 100)) won++;
            var sb = new StringBuilder("TEST, nobody is paid. Jackpot " + (_cfg.Jackpot ? "ON" : "OFF") + ", rolls " + n + ", won " + won + " = " + (100.0 * won / n).ToString("0.00", Inv) + " %\n");
            foreach (Boss b in _cfg.Bosses) sb.Append(b.Name).Append(": usual ").Append(Gold(b.Gold)).Append(" + bonus ").Append(Gold(Bonus(b))).Append(" = ").Append(Gold(b.Gold * _cfg.JackpotMultiplier)).Append(" gold\n");
            arg.ReplyWith(sb.ToString());
        }

        #endregion

        #region Admin

        private static bool Allowed(ConsoleSystem.Arg arg) { return arg.Connection == null || arg.IsAdmin; }

        [ConsoleCommand("observershop.status")]
        private void CmdStatus(ConsoleSystem.Arg arg)
        {
            if (!Allowed(arg)) return;
            var sb = new StringBuilder();
            sb.Append("ObserverShop 2.0.0, ").Append(!_ready ? "CLOSED, see config" : _standby ? "STANDBY, unload " + OldPlugin : "ACTIVE");
            sb.Append("\nButton Hud.Menu, background ").Append(_color).Append(", ").Append(_min).Append(" -> ").Append(_max).Append(" (").Append(_layoutSource).Append("), picture ").Append(_imageSource).Append(", id ").Append(_image);
            sb.Append("\nButton shown to ").Append(_viewers.Count).Append(", menus open ").Append(_menus.Count).Append(", flights ").Append(_flights.Count).Append(", smokes ").Append(_smokes.Count);
            sb.Append("\nEconomics ").Append(Economics != null ? "OK" : "NOT LOADED").Append(", ObserverBosses ").Append(ObserverBosses != null ? "OK" : "NOT LOADED").Append(", cooldowns ").Append(_cfg.PlayerCooldown).Append("s player / ").Append(_cfg.GlobalCooldown).Append("s global\n");
            for (int i = 0; i < _cfg.Tiers.Count && _ready; i++) sb.Append(i + 1).Append(". ").Append(_cfg.Tiers[i].Name).Append(": ").Append(Gold(_cfg.Tiers[i].Price)).Append(" gold, ").Append(Available(i + 1) ? "open" : "closed").Append('\n');
            arg.ReplyWith(sb.ToString());
        }

        [ConsoleCommand("observershop.reload")]
        private void CmdReload(ConsoleSystem.Arg arg)
        {
            if (!Allowed(arg)) return;
            ReadLayout(); LoadImage();
            foreach (BasePlayer p in BasePlayer.activePlayerList) Draw(p);
            arg.ReplyWith("Picture " + _imageSource + ", button " + _min + " -> " + _max);
        }

        // Flight and smoke without a player, gold or cooldown. The helicopter is removed on arrival.
        [ConsoleCommand("observershop.flighttest")]
        private void CmdFlightTest(ConsoleSystem.Arg arg)
        {
            int level = arg.GetInt(0);
            if (!Allowed(arg)) return;
            if (!_ready || level < 1 || level > 5) { arg.ReplyWith("Usage: observershop.flighttest <1-5> <x> <z>"); return; }
            var target = new Vector3(arg.GetFloat(1), 0f, arg.GetFloat(2));
            bool ok = !_flights.ContainsKey((ulong)level) && StartFlight((ulong)level, null, level, target, true);
            arg.ReplyWith(ok ? "Flight test started, the result is in the log" : "Flight test refused");
        }

        [ConsoleCommand("observershop.smoketest")]
        private void CmdSmokeTest(ConsoleSystem.Arg arg)
        {
            int level = arg.GetInt(0);
            if (!Allowed(arg)) return;
            if (!_ready || level < 1 || level > 5) { arg.ReplyWith("Usage: observershop.smoketest <1-5> <x> <z>"); return; }
            var place = new Vector3(arg.GetFloat(1), 0f, arg.GetFloat(2));
            place.y = TerrainMeta.HeightMap.GetHeight(place) + 0.5f;
            arg.ReplyWith(ShowSmoke(level, place, _cfg.SmokeSeconds, true) ? "Smoke started" : "Smoke failed, see the log");
        }

        #endregion
    }
}
