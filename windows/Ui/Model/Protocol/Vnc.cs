using System;
using Newtonsoft.Json;
using _1RM.Model.Protocol.Base;

namespace _1RM.Model.Protocol
{
    // ReSharper disable once InconsistentNaming
    public class VNC : ProtocolBaseWithAddressPortUserPwd
    {
        public enum EVncWindowResizeMode
        {
            Stretch = 0,
            Fixed = 1,
        }

        public static string ProtocolName = "VNC";
        public VNC() : base(ProtocolName, "VNC.V1", "VNC")
        {
            base.Port = "5900";
            base.UserName = "";
        }

        private EVncWindowResizeMode? _vncWindowResizeMode = EVncWindowResizeMode.Stretch;

        private string _viewerPath = string.Empty;
        public string ViewerPath
        {
            get => _viewerPath;
            set => SetAndNotifyIfChanged(ref _viewerPath, value ?? string.Empty);
        }

        public static string? ResolveViewerExecutable(string? configuredPath)
        {
            var custom = (configuredPath ?? string.Empty).Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(custom) && System.IO.File.Exists(custom))
                return custom;

            var candidates = new[]
            {
                @"C:\Program Files\TightVNC\tvnviewer.exe",
                @"C:\Program Files (x86)\TightVNC\tvnviewer.exe",
                @"C:\Program Files\RealVNC\VNC Viewer\vncviewer.exe",
                @"C:\Program Files (x86)\RealVNC\VNC Viewer\vncviewer.exe",
                @"C:\Program Files\TigerVNC\vncviewer.exe",
                @"C:\Program Files (x86)\TigerVNC\vncviewer.exe",
                @"C:\Program Files\uvnc bvba\UltraVNC\vncviewer.exe",
            };
            foreach (var c in candidates)
            {
                if (System.IO.File.Exists(c)) return c;
            }
            return null;
        }

        public EVncWindowResizeMode? VncWindowResizeMode
        {
            get => _vncWindowResizeMode;
            set => SetAndNotifyIfChanged(ref _vncWindowResizeMode, value);
        }

        public override bool IsOnlyOneInstance()
        {
            return true;
        }

        public override ProtocolBase? CreateFromJsonString(string jsonString)
        {
            try
            {
                return JsonConvert.DeserializeObject<VNC>(jsonString);
            }
            catch (Exception e)
            {
                LocalDiagnostics.Record(LocalDiagnostics.Level.Debug, e);
                return null;
            }
        }

        public override double GetListOrder()
        {
            return 1;
        }

        public override bool ShowUserNameInput()
        {
            return false;
        }

        public override bool ShowPasswordInput()
        {
            return true;
        }

        public override bool ShowPrivateKeyInput()
        {
            return false;
        }
    }
}