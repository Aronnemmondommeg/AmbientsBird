using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace AmbientsBird
{
    using ClimateZonePreference = Dictionary<ClimateZone, float>;

    public enum SpeciesBehaviour
    {
        Diurnal,
        Nocturnal,
    }

    public enum ClimateZone
    {
        Arctic, // permafrost //at least this works reliably
        Taiga, // boreal forest / subarctic
        Tundra, // treeless, cold, low rainfall
        TemperateCold, // cold temperate, deciduous
        TemperateWarm, // warm temperate, mixed forest
        Mediterranean, // dry warm summers, wet winters
        Grassland, // steppe / prairie   //this is really terrible to be honest because grasslands are not a climatic biome and can be found basically everywhere and also theres a lot of stuff that makes these like grazing and stuff so whatever
        Savannah, // tropical dry
        TropicalForest, // rainforest / jungle //this climate doesnt really exists in the game?? ( there are bamboos and stuff but ive never found real rainforest kind of stuff)
        HotDesert, // hot and dry
        ColdDesert, // cold and dry
        Wetland, // high rainfall, low temp variation // not a real thing also
        Ocean, // deep ocean, not land
        ShallowOcean, // shallow ocean, not land
    }

    public struct SeasonalClimateProfile
    {
        public float BaseTemperature; // WorldGenTemperature — no seasonal noise
        public float SummerTemp; // hottest month peak
        public float WinterTemp; // coldest month peak
        public float TempRange; // SummerTemp - WinterTemp
        public float Rainfall;
    }

    public class SpeciesSound
    {
        [JsonProperty("path")]
        public String Path;

        [JsonProperty("weight")]
        public double Weight = 1.0;
    }

    public class SpeciesInfo
    {
        [JsonProperty("name")]
        public String Name;

        [JsonProperty("winterClimatePreference")]
        public ClimateZonePreference winterClimatePreference;

        [JsonProperty("summerClimatePreference")]
        public ClimateZonePreference summerClimatePreference;

        [JsonProperty("sounds")]
        public SpeciesSound[] sounds;

        [JsonProperty("behaviour")]
        public SpeciesBehaviour behaviour;
    }

    public static class RandomExtensions
    {
        public static double NextDouble(this Random random, double minValue, double maxValue)
        {
            return random.NextDouble() * (maxValue - minValue) + minValue;
        }

        public static T PickWeighted<T>(
            this Random random,
            T[] items,
            System.Func<T, double> weightSelector
        )
        {
            double total = 0.0;
            double[] cumulativeWeights = new double[items.Length];

            for (int i = 0; i < items.Length; i++)
            {
                double weight = weightSelector(items[i]);
                total += weight;
                cumulativeWeights[i] = total;
            }

            double rand = random.NextDouble(0, total);
            int index = Array.BinarySearch(cumulativeWeights, rand);
            if (index < 0)
                index = ~index;
            if (index >= items.Length)
                index = items.Length - 1;
            return items[index];
        }
    }

    public class AmbientsBirdModSystem : ModSystem
    {
        private ICoreClientAPI capi;
        private WeatherSystemClient weatherAPI;
        private SpeciesInfo[] speciesInfoList;
        private BlockPos spawnOffset;
        private Random randomGenerator;

        const int mapRegionNumChunks = 16;
        const int mapRegionSize = mapRegionNumChunks * GlobalConstants.ChunkSize;
        const int chunkRadius = 2;
        const int maxSpeciesPerChunk = 7;
        const float twilightTreshold = 0.1f;
        const float middayActivity = 0.3f;
        int chunkRadiusBlocks = (int)Math.Floor((double)GlobalConstants.ChunkSize / 2);

        // Called on server and client
        // Useful for registering block/entity classes on both sides
        public override void Start(ICoreAPI api)
        {
            Mod.Logger.Notification("Hello from ambientsbird mod: " + api.Side);
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            Mod.Logger.Notification(
                "Hello from ambientsbird mod server side: " + Lang.Get("ambientsbird:hello")
            );
        }

        public override void StartClientSide(ICoreClientAPI api)
        {
            Mod.Logger.Notification(
                "Hello from ambientsbird mod client side: " + Lang.Get("ambientsbird:hello")
            );

            capi = api;
            api.Event.BlockTexturesLoaded += Initialize;
            api.Event.RegisterGameTickListener(OnGameTick, 5000);
        }

        public ClimateZone ClassifyClimate(
            SeasonalClimateProfile climateProfile,
            float forestDensity,
            float oceanDepth
        ) //here we classify the climate of a place but looking at these wonderful values.
        { //you could finetune these for days but i kind of just gave up atp, i think i should just use the biomes mod as dependency but for now its okay ig
            float tBase = climateProfile.BaseTemperature; //also ive tried to match these to the koppen definitions loosely, but of course i have no clue how the game handles tree and stuff spawning so it might not match that accurately
            float tRange = climateProfile.TempRange;
            float rain = climateProfile.Rainfall;

            if (oceanDepth > 400) // seems to works mostly for whatever reason
            {
                return ClimateZone.Ocean;
            }
            else if (oceanDepth > 300)
            {
                return ClimateZone.ShallowOcean;
            }
            // --- POLAR ---
            if ((climateProfile.SummerTemp < 0f) || climateProfile.WinterTemp < -38)
                return ClimateZone.Arctic; // too cold even in summer

            // --- TUNDRA / SUBARCTIC ---
            // Cold winters, short cool summers, moderate swing
            if (climateProfile.WinterTemp < -15f && climateProfile.SummerTemp < 15f)
                return rain > 0.4f ? ClimateZone.Taiga : ClimateZone.Tundra;

            // --- CONTINENTAL / BOREAL ---
            // Large seasonal swing is the defining feature (steppe/prairie vs forest)
            if (tRange > 32f)
            {
                if (forestDensity > 0.3f)
                    return ClimateZone.Taiga;
                if (rain > 0.2f)
                    return ClimateZone.Grassland; // steppe
                return ClimateZone.ColdDesert; // cold desert (Gobi-like)
            }

            // --- TEMPERATE (moderate swing, 15–30°C range) ---
            if (tRange > 25f)
            {
                if (forestDensity > 0.3)
                {
                    if (tBase < 10)
                        return ClimateZone.TemperateCold;
                    return ClimateZone.TemperateWarm;
                }
                if (rain > 0.2)
                    return ClimateZone.Grassland;
                return ClimateZone.ColdDesert;
            }

            // --- LOW SEASONAL SWING (tropics / mediterranean / oceanic) ---
            // Small range means either tropics or mediterranean
            if (tRange <= 25f)
            {
                if (tBase > 18f)
                {
                    // TRUE TROPICS — hot and stable year-round
                    if (rain > 0.6f && forestDensity > 0.7)
                        return ClimateZone.TropicalForest;
                    if (rain > 0.3f && forestDensity > 0.3)
                        return ClimateZone.Savannah;

                    return ClimateZone.HotDesert;
                }
                // Oceanic / mild — small swing but not tropical
                return (climateProfile.SummerTemp < 25f)
                    ? ClimateZone.TemperateWarm
                    : ClimateZone.Mediterranean;
            }

            // --- MEDITERRANEAN ---
            // Warm base, moderate swing, DRY summers (low rainfall)
            //if (tBase > 15f && rain < 0.45f && climateProfile.WinterTemp > 0f)
            //{
            //  return ClimateZone.Mediterranean;
            //}

            // --- FALLBACK ---
            return rain > 0.5f ? ClimateZone.TemperateWarm : ClimateZone.Grassland;
            // this still returns some weird stuff sometimes, but its mostly okay
        }

        public SeasonalClimateProfile GetSeasonalProfile(BlockPos pos) // this is obviously ai, but it works and isnt that complicated tbh so there you go
        {
            double daysPerYear = capi.World.Calendar.DaysPerYear;
            EnumHemisphere hemisphere = capi.World.Calendar.GetHemisphere(pos);
            // ForSuppliedDate uses totalDays to determine yearRel internally
            // Northern hemisphere: winter = day 0 (Jan), summer = day ~half year (Jul)
            // We sample at noon (+ 0.5) to avoid diurnal noise pulling results low
            double noonOffset = 0.5; // halfway through day = midday

            double winterDate = noonOffset;
            double summerDate = (daysPerYear / 2.0) + noonOffset;

            if (hemisphere == EnumHemisphere.South)
            {
                (winterDate, summerDate) = (summerDate, winterDate);
            }

            // Sample at peak winter (day 0 = January 1st, coldest)
            ClimateCondition winter = capi.World.BlockAccessor.GetClimateAt(
                pos,
                EnumGetClimateMode.ForSuppliedDateValues,
                winterDate // Jan 1st noon in northern hemisphere, June otherwise
            );

            // Sample at peak summer (halfway through year = July, hottest)
            ClimateCondition summer = capi.World.BlockAccessor.GetClimateAt(
                pos,
                EnumGetClimateMode.ForSuppliedDateValues,
                summerDate // June 1st noon in northern hemisphere, Jan otherwise
            );

            // WorldGenValues gives the stable base temp with no seasonal/daily noise
            ClimateCondition worldgen = capi.World.BlockAccessor.GetClimateAt(
                pos,
                EnumGetClimateMode.WorldGenValues
            );

            //Mod.Logger.Chat($"hemisphere is {hemisphere}, wintertemp is {winter.Temperature}, summertemp is {summer.Temperature}, winterdate is {winterDate}, summerdate is {summerDate}");
            // ForestDensity and ShrubDensity only come from WorldGenValues
            return new SeasonalClimateProfile
            {
                BaseTemperature = worldgen.WorldGenTemperature,
                SummerTemp = summer.Temperature,
                WinterTemp = winter.Temperature,
                TempRange = Math.Abs(summer.Temperature - winter.Temperature),
                Rainfall = worldgen.Rainfall,
            };
        }

         //this stuff is for figuring out if its dark outside or not to properly simulate nocturnal behaviours, but it doesnt seem to work that well
        private float getBirdActivity(float rainfall, Vec3f sunPosition)
        {
            float product = sunPosition.Dot(new Vec3f(0.0f, 1.0f, 0.0f));
            float t = (float)(Math.Sqrt(1 - middayActivity) + 1) / (twilightTreshold + 1); //just a bunch of bullshit lowkey
            float dayActivity = -(float)Math.Pow(t * (product + twilightTreshold) - 1, 2) + 1; //this is an expression that is supposed to be like a M shape (mcdonalds sign for the americans)
            //Mod.Logger.Chat($"dayactivity is {dayActivity}");
            return Math.Clamp(dayActivity, 0, 1);
        }

        private bool isSpeciesActive(
            SpeciesInfo species,
            ClimateZone zone,
            float temperature,
            float rainfall,
            float season,
            int time,
            float birdActivity
        )
        {
            //here is the magic where the happens
            //just kidding here it just goes through all the species and decides if they are active at a specific time and climate
            float winZonePreference = species.winterClimatePreference.Get(zone, 0);
            float sumZonePreference = species.summerClimatePreference.Get(zone, 0); //the multiplying is so we can configure how active are the birds in winter and at night compared to the day
            if (birdActivity > twilightTreshold && species.behaviour == SpeciesBehaviour.Diurnal) //this thing is a nightmare
            {
                // so that in colder regions the sounds die down with winter, but in warmer climates
                // it doesnt (not sure if i should add warm temp here tbh)
                if (
                    (zone == ClimateZone.Taiga)
                    || (zone == ClimateZone.Tundra)
                    || zone == ClimateZone.Arctic
                    || zone == ClimateZone.TemperateCold
                )
                {
                    //season is 0 at jan and 1 at dec 31 (idk if thats the last day but you get the point)
                    if ((season >= 0 && season < 0.25) || (season > 0.75))
                    {
                        //winter
                        // this is for making less species active during storms, and or winter
                        // altough im not sure what the rainfall value actually represents
                        return randomGenerator.NextDouble()
                            < (winZonePreference - rainfall / 5) * 0.001;
                    }
                    else
                    {
                        //summer
                        return randomGenerator.NextDouble()
                            < (sumZonePreference - (rainfall / 5)) * 0.1;
                    }
                }
                else
                {
                    if ((season >= 0 && season < 0.25) || (season > 0.75))
                    {
                        //winter
                        return randomGenerator.NextDouble()
                            < (winZonePreference - rainfall / 5) * 0.1;
                    }
                    else
                    {
                        //summer
                        return randomGenerator.NextDouble()
                            < (sumZonePreference - (rainfall / 5)) * 0.1;
                    }
                }
            }
            else if (
                birdActivity < twilightTreshold
                && species.behaviour == SpeciesBehaviour.Nocturnal
            )
            {
                if ((season >= 0 && season < 0.25) || (season > 0.75))
                {
                    //winter
                    return randomGenerator.NextDouble() < (winZonePreference - rainfall / 5) * 0.08; //this is for making less species active during storms
                }
                else
                {
                    //summer
                    return randomGenerator.NextDouble() < (sumZonePreference - rainfall / 5) * 0.1;
                }
            }
            else
            {
                return false;
            }
        }

        private List<SpeciesInfo> getActiveSpecies(
            ClimateZone zone,
            float temperature,
            float rainfall,
            float season,
            int time,
            float birdActivity
        )
        {
            //we need the species that are active in a climate in a list so we can go through each to play them
            List<SpeciesInfo> activeSpecies = [];
            foreach (SpeciesInfo species in speciesInfoList)
            {
                if (
                    isSpeciesActive(
                        species,
                        zone,
                        temperature,
                        rainfall,
                        season,
                        time,
                        birdActivity
                    )
                )
                {
                    activeSpecies.Add(species);
                }
            }

            return activeSpecies;
        }

        private void Initialize()
        {
            randomGenerator = new Random();

            IAsset asset = capi.Assets.Get(
                new AssetLocation("ambientsbird", "config/animals.json")
            );
            speciesInfoList = JsonConvert.DeserializeObject<SpeciesInfo[]>(asset.ToText());

            Mod.Logger.Chat("OnAssetsFinalized called from AmbientBird mod");
            // WeatherSimulationSystem is registered by the base game as a ModSystem
            // We retrieve it this way to ensure it's fully initialised
            weatherAPI = capi.ModLoader.GetModSystem<WeatherSystemClient>();
            spawnOffset = capi.World.DefaultSpawnPosition.AsBlockPos;

            if (weatherAPI == null)
            {
                Mod.Logger.Warning("AmbientsBird: Could not find WeatherSimulationSystem!");
            }
            else
            {
                Mod.Logger.Notification("AmbientsBird: Weather API found OK.");
            }
        }

        private void OnGameTick(float dt)
        {
            if (weatherAPI == null)
                return;
            if (capi.World?.Player?.Entity == null)
                return;

            EntityPos playerPos = capi.World.Player.Entity.Pos;
            EntityPos playerRealPos = new EntityPos(
                playerPos.X - spawnOffset.X,
                playerPos.Y,
                playerPos.Z - spawnOffset.Z
            );
            // theres these weird offsets that are applied to the player position
            // so we need to subtract them to get the real position but some of the
            // other APIs still use the offset position so we need to keep both around
            BlockPos playerRealBlockPos = playerRealPos.AsBlockPos;
            BlockPos playerBlockPos = playerPos.AsBlockPos;
            Vec3f sunPosition = capi.World.Calendar.SunPositionNormalized; // this might or might not be the right way to get the sun position, but it seems to work for now

            int playerChunkX = (int)
                Math.Floor((double)playerBlockPos.X / GlobalConstants.ChunkSize);
            int playerChunkZ = (int)
                Math.Floor((double)playerBlockPos.Z / GlobalConstants.ChunkSize);
            int playerRegionX = (int)Math.Floor((double)playerBlockPos.X / mapRegionSize);
            int playerRegionZ = (int)Math.Floor((double)playerBlockPos.Z / mapRegionSize);
            int playerRegionChunkX = playerChunkX % mapRegionNumChunks;
            int playerRegionChunkZ = playerChunkZ % mapRegionNumChunks;

            // we go through the nearby regions and their chunks so we can get the weather data
            // to determine the climate we're in, some of the data is regional and others are
            // for chunks so we need a lot of this
            for (
                int chunkX = playerChunkX - chunkRadius;
                chunkX <= playerChunkX + chunkRadius;
                chunkX++
            )
            {
                for (
                    int chunkZ = playerChunkZ - chunkRadius;
                    chunkZ <= playerChunkZ + chunkRadius;
                    chunkZ++
                )
                {
                    IMapChunk chunk = capi.World.BlockAccessor.GetMapChunk(chunkX, chunkZ);
                    if (chunk == null)
                        continue;
                    int[] chunkYValues = chunk.WorldGenTerrainHeightMap.ToInts();
                    int chunkCenterX = (chunkX * GlobalConstants.ChunkSize + chunkRadiusBlocks);
                    int chunkCenterZ = (chunkZ * GlobalConstants.ChunkSize + chunkRadiusBlocks);
                    int chunkcenterY = (int)Math.Ceiling((double)chunkYValues.Average()); //averaging the surface height of a chunk seems to work okay

                    int mapX = chunkCenterX - spawnOffset.X;
                    int mapZ = chunkCenterZ - spawnOffset.Z;

                    ClimateCondition climate = capi.World.BlockAccessor.GetClimateAt(
                        new BlockPos(chunkCenterX, chunkcenterY, chunkCenterZ),
                        EnumGetClimateMode.NowValues // accounts for current season/time
                    );
                    int regionX = chunkX / mapRegionNumChunks;
                    int regionZ = chunkZ / mapRegionNumChunks;
                    IMapRegion region = capi.World.BlockAccessor.GetMapRegion(regionX, regionZ);
                    if (region == null)
                    {
                        continue;
                    }
                    // here we get the maps we need, i honestly dont really know what the oceanmap is
                    // its some 16bit float or whatever and it just seems to work with the values i have now,
                    // but there still are issues with shore detection
                    IntDataMap2D forestMap = region.ForestMap;
                    IntDataMap2D oceanMap = region.OceanMap;

                    int regionChunkX = chunkX % mapRegionNumChunks;
                    int regionChunkZ = chunkZ % mapRegionNumChunks;

                    float forestCoverage = (
                        forestMap.GetUnpaddedInt(regionChunkX, regionChunkZ) / 255f
                    );
                    float oceanDepth = oceanMap.GetUnpaddedInt(regionChunkX, regionChunkZ);
                    float temperature = climate.Temperature;
                    float rain = climate.Rainfall;
                    int timeOfDay = capi.World.Calendar.FullHourOfDay;
                    float season = capi.World.Calendar.GetSeasonRel(playerBlockPos); // im so glad this is in the api

                    SeasonalClimateProfile profile = GetSeasonalProfile(
                        new BlockPos(chunkCenterX, chunkcenterY, chunkCenterZ)
                    );

                    ClimateZone zone = ClassifyClimate(profile, forestCoverage, oceanDepth);
                    //debugging
                    //Mod.Logger.Chat($"The climatezone is: {zone}, at coordinates ({mapX},{chunkcenterY},{mapZ}) with forest cover of: {forestCoverage}, rain is {rain}, birdactivity is {getBirdActivity(rain, capi.World.Calendar.SunPositionNormalized)} bild is 2");

                    float birdActivity = getBirdActivity(
                        rain,
                        capi.World.Calendar.SunPositionNormalized
                    );
                    SpeciesInfo[] activeSpecies = getActiveSpecies(
                            zone,
                            temperature,
                            rain,
                            season,
                            timeOfDay,
                            birdActivity
                        )
                        .ToArray();
                    int chunkHashCode = chunk.GetHashCode();
                     // okay so this stuff is to make so that in a specific chunk the species that are heard
                     // there are consistent ( always the same (might be annoying though long term?))
                    Random chunkRandomEngine = new Random(chunkHashCode);
                    chunkRandomEngine.Shuffle(activeSpecies);

                    foreach (SpeciesInfo species in activeSpecies.Take(maxSpeciesPerChunk))
                    {
                        int birdRandomSeed = chunkHashCode + species.Name.GetHashCode();
                        Random birdRandomEngine = new Random(birdRandomSeed);
                         // and this is so that the sounds are not coming from the center of the chunk always
                         // but rather offset by a specific amount for every species so its more varied ig
                        double chunkOffsetX = birdRandomEngine.NextDouble(
                            -chunkRadiusBlocks,
                            chunkRadiusBlocks
                        );
                        double chunkOffsetY = birdRandomEngine.NextDouble(1, 8);
                        double chunkOffsetZ = birdRandomEngine.NextDouble(
                            -chunkRadiusBlocks,
                            chunkRadiusBlocks
                        );

                        SpeciesSound sound = randomGenerator.PickWeighted(
                            species.sounds,
                            s => s.Weight
                        ); // picks a sound from the json with the weight supplied

                        capi.World.PlaySoundAt(
                            new AssetLocation("ambientsbird", $"sounds/{sound.Path}"),
                            chunkCenterX + (int)chunkOffsetX,
                            chunkcenterY + (int)chunkOffsetY,
                            chunkCenterZ + (int)chunkOffsetZ,
                            null,
                            true,
                            32f,
                            (float)randomGenerator.NextDouble(0.4, 2) // plays the sound and with gods grace it works
                        );
                        // debug
                        // Mod.Logger.Chat($"Sound of {species.Name} ({sound.Path}) played at {mapX},{mapZ}, climate ");
                    }
                }
            }
        }
    }
}
