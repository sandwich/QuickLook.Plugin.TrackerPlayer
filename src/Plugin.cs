using System;
using System.IO;
using System.Linq;
using System.Windows;
using QuickLook.Common.Plugin;

namespace QuickLook.Plugin.TrackerPlayer
{
    public class Plugin : IViewer
    {
        PlayerPanel panel;

        // Above the built-in video viewer, which would otherwise grab .mod (also a camcorder video extension).
        // CanHandle checks the file header, so camcorder .mod files still fall through to it.
        public int Priority => 10;

        public void Init() { }

        public bool CanHandle(string path)
        {
            if (Directory.Exists(path)) return false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return Module.Extensions.Contains(ext) && Module.Sniff(path);
        }

        public void Prepare(string path, ContextObject context)
        {
            context.PreferredSize = new Size(560, 420);
            context.CanResize = true;
            context.Theme = Themes.Dark;
        }

        public void View(string path, ContextObject context)
        {
            context.Title = Path.GetFileName(path);
            panel = new PlayerPanel();
            context.ViewerContent = panel;
            try
            {
                var module = Module.Load(path);
                if (!string.IsNullOrWhiteSpace(module.Title))
                    context.Title = $"{module.Title}  ({Path.GetFileName(path)})";
                panel.Start(module);
            }
            catch (Exception ex)
            {
                panel.ShowError("Could not load module: " + ex.Message);
            }
            context.IsBusy = false;
        }

        public void Cleanup()
        {
            panel?.Dispose();
            panel = null;
        }
    }
}
