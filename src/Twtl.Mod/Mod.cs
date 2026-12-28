using Colossal.Logging;
using Game;
using Game.Modding;
using Game.Prefabs;
using Game.SceneFlow;
using System.IO;
using Twtl.Mod.RoadBuilderIntegration;
using Unity.Entities;

namespace Twtl.Mod
{
    public sealed class Mod : IMod
    {
        internal static readonly ILog Log = LogManager.GetLogger("TwoWayTurnLane").SetShowsErrorsInUI(true);
        private TurnLanePrefabSystem? turnLanePrefab;
        private TurnLanePathSystem? turnLanePath;
        private TurnLaneControlSystem? trafficControl;
        private DrivewayRoutingSystem? drivewayRouting;
        private TurnLanePrefabSystem.LaneNames? names;

        public void OnLoad(UpdateSystem updateSystem)
        {
            TrafficWindow.Enabled = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "--twtl-observe") >= 0;
            // A launcher may discard extra arguments. Only consume our exact one-shot request.
            try
            {
                string request = System.IO.Path.Combine(UnityEngine.Application.persistentDataPath,
                    "ModsSettings", "TwoWayTurnLane", "observe-next-launch.txt");
                if (System.IO.File.Exists(request) && System.IO.File.ReadAllText(request).Trim() == "TWTL-OBS-ONCE")
                {
                    System.IO.File.Delete(request);
                    TrafficWindow.Enabled = true;
                }
            }
            catch (System.Exception error)
            {
                Log.Warn("Could not consume the traffic observation request: " + error.Message);
            }
            if (TrafficWindow.Enabled) Log.Info("[TWTL-OBS] Traffic observation enabled for this session.");
            Log.Info("Registering the Road Builder shared turn lane and live traffic controller.");
            var manager = GameManager.instance;
            // Cities II creates IMod instances without running constructors
            // or field initializers. Create the dictionary during OnLoad.
            names = new TurnLanePrefabSystem.LaneNames();
            foreach (var locale in manager.localizationManager.GetSupportedLocales())
                manager.localizationManager.AddSource(locale, names);
            if (manager.modManager.TryGetExecutableAsset(this, out var asset))
            {
                string folder = Path.Combine(Path.GetDirectoryName(asset.path), "Icons");
                if (File.Exists(Path.Combine(folder, "TwoWayTurnLane.svg")))
                {
                    Colossal.UI.UIManager.defaultUISystem.AddHostLocation("twtlicons", folder, false);
                    TurnLanePrefabSystem.Icon = "coui://twtlicons/TwoWayTurnLane.svg";
                }
            }
            // Road Builder registers its saved road prefabs from MainLoop after
            // generation data exists.
            // AddPrefab creates Created entities immediately. Run before PrefabSystem so its
            // same-frame PrefabUpdate lets Road Builder discover them before marker cleanup.
            updateSystem.UpdateBefore<TurnLanePrefabSystem, PrefabSystem>(SystemUpdatePhase.MainLoop);
            updateSystem.UpdateBefore<TurnArrowSystem, Game.Objects.UpdateCollectSystem>(SystemUpdatePhase.Modification5);
            updateSystem.UpdateBefore<TurnArrowSystem, Game.Net.UpdateCollectSystem>(SystemUpdatePhase.Modification5);
            updateSystem.UpdateBefore<TurnArrowSystem, Game.Objects.SearchSystem>(SystemUpdatePhase.Modification5);
            updateSystem.UpdateBefore<TurnArrowSystem, Game.Net.SearchSystem>(SystemUpdatePhase.Modification5);
            updateSystem.UpdateBefore<ExcludeMarkingsSystem, Game.Serialization.SerializerSystem>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateAfter<RestoreMarkingsSystem, Game.Serialization.SerializerSystem>(SystemUpdatePhase.Serialize);
            updateSystem.UpdateAfter<TurnLanePathSystem, Game.Pathfind.LaneDataSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateBefore<TurnLanePathSystem, Game.Pathfind.LanesModifiedSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateBefore<DrivewayRoutingSystem, Game.Simulation.CarNavigationSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<TurnLaneControlSystem, Game.Simulation.CarNavigationSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<TurnLaneControlSystem, Game.Simulation.CarMoveSystem>(SystemUpdatePhase.GameSimulation);
            turnLanePrefab = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<TurnLanePrefabSystem>();
            turnLanePath = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<TurnLanePathSystem>();
            trafficControl = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<TurnLaneControlSystem>();
            drivewayRouting = World.DefaultGameObjectInjectionWorld.GetOrCreateSystemManaged<DrivewayRoutingSystem>();
        }

        public void OnDispose()
        {
            if (turnLanePrefab != null) turnLanePrefab.Enabled = false;
            if (turnLanePath != null)
            {
                turnLanePath.Enabled = false;
                turnLanePath.ReleaseResources();
            }
            if (trafficControl != null) trafficControl.Enabled = false;
            if (drivewayRouting != null) drivewayRouting.Enabled = false;
            if (names != null)
            {
                var manager = GameManager.instance.localizationManager;
                foreach (var locale in manager.GetSupportedLocales())
                    manager.RemoveSource(locale, names);
                names = null;
            }
        }
    }
}
