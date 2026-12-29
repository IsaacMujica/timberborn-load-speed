using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Bindito.Core;
using Timberborn.Modding;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace LoadSpeed
{
    // The settings page needs the Mod Settings mod, so it is a second assembly in a .bin file: the game would load a
    // .dll at once and fail without Mod Settings. The game loads every mod's DLLs before it starts the first mod, so
    // Available is right from StartMod on.
    internal static class OptionalSettings
    {
        internal static string ModPath;
        internal static readonly bool Available = Find("ModSettings.Core") != null;
        private static Assembly page;

        internal static void Install(Action<IConfigurator> install)
        {
            if (!Available) return;
            try
            {
                if (page == null)
                {
                    AppDomain.CurrentDomain.AssemblyResolve += (_, wanted) => Find(new AssemblyName(wanted.Name).Name);
                    page = Assembly.Load(File.ReadAllBytes(Path.Combine(ModPath, "LoadSpeed.ModSettings.bin")));
                }
                install((IConfigurator)Activator.CreateInstance(page.GetType("LoadSpeed.Settings.SettingsConfigurator", true)));
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LoadSpeed] the settings page could not be added: " + e);
            }
        }

        private static Assembly Find(string name) =>
            AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
    }

    // The first moment a mod of ours is handed the list of enabled mods.
    internal sealed class ReadAheadStarter : ILoadableSingleton
    {
        private readonly ModRepository mods;

        public ReadAheadStarter(ModRepository mods) => this.mods = mods;

        public void Load() => ReadAhead.Start(mods);
    }

    [Context("MainMenu")]
    public sealed class LoadSpeedMenuConfigurator : Configurator
    {
        protected override void Configure()
        {
            Bind<ReadAheadStarter>().AsSingleton();
            OptionalSettings.Install(Install);
        }
    }

    [Context("Game")]
    public sealed class LoadSpeedGameConfigurator : Configurator
    {
        protected override void Configure()
        {
            Bind<ReadAheadStarter>().AsSingleton();
            if (SelfCheck.On) Bind<SelfCheck>().AsSingleton();
            OptionalSettings.Install(Install);
        }
    }
}
