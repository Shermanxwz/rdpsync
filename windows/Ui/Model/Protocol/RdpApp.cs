using System.Linq;
using System;
using Newtonsoft.Json;
using _1RM.Model.Protocol.Base;
using _1RM.Service;
using _1RM.Utils;
using _1RM.Utils.RdpFile;

namespace _1RM.Model.Protocol
{
    public sealed class RdpApp : ProtocolBaseWithAddressPortUserPwd
    {
        public static string ProtocolName = "RemoteApp";
        public RdpApp() : base(ProtocolName, "RemoteApp.V1", "RemoteApp")
        {
            base.Port = "3389";
            base.UserName = "Administrator";
        }

        private string _remoteApplicationName = "";
        public string RemoteApplicationName
        {
            get => _remoteApplicationName;
            set => SetAndNotifyIfChanged(ref _remoteApplicationName, value);
        }

        private string _remoteApplicationProgram = "";

        public string RemoteApplicationProgram
        {
            get => _remoteApplicationProgram;
            set => SetAndNotifyIfChanged(ref _remoteApplicationProgram, value);
        }

        private EAudioRedirectionMode? _audioRedirectionMode = EAudioRedirectionMode.RedirectToLocal;
        public EAudioRedirectionMode? AudioRedirectionMode
        {
            get => _audioRedirectionMode;
            set => SetAndNotifyIfChanged(ref _audioRedirectionMode, value);
        }

        private EAudioQualityMode? _audioQualityMode = EAudioQualityMode.Dynamic;
        public EAudioQualityMode? AudioQualityMode
        {
            get => _audioQualityMode;
            set => SetAndNotifyIfChanged(ref _audioQualityMode, value);
        }


        private string _rdpFileAdditionalSettings = "";
        public string RdpFileAdditionalSettings
        {
            get => _rdpFileAdditionalSettings;
            set => SetAndNotifyIfChanged(ref _rdpFileAdditionalSettings, value);
        }

        public override bool IsOnlyOneInstance()
        {
            return false;
        }

        public override ProtocolBase? CreateFromJsonString(string jsonString)
        {
            try
            {
                return JsonConvert.DeserializeObject<RdpApp>(jsonString);
            }
            catch (Exception e)
            {
                LocalDiagnostics.Record(LocalDiagnostics.Level.Debug, e);
                return null;
            }
        }

        public override double GetListOrder()
        {
            return 0.1;
        }

        /// <summary>
        /// To rdp file object
        /// </summary>
        /// <returns></returns>
        private string _domain = "";
        public string Domain { get => _domain; set => SetAndNotifyIfChanged(ref _domain, value); }

        private bool? _enableClipboard = true;
        public bool? EnableClipboard { get => _enableClipboard; set => SetAndNotifyIfChanged(ref _enableClipboard, value); }

        private bool? _enableDiskDrives = false;
        public bool? EnableDiskDrives { get => _enableDiskDrives; set => SetAndNotifyIfChanged(ref _enableDiskDrives, value); }

        private bool? _enableRedirectDrivesPlugIn = false;
        public bool? EnableRedirectDrivesPlugIn { get => _enableRedirectDrivesPlugIn; set => SetAndNotifyIfChanged(ref _enableRedirectDrivesPlugIn, value); }

        private bool? _enableAudioCapture = false;
        public bool? EnableAudioCapture { get => _enableAudioCapture; set => SetAndNotifyIfChanged(ref _enableAudioCapture, value); }

        private bool? _enablePrinters = false;
        public bool? EnablePrinters { get => _enablePrinters; set => SetAndNotifyIfChanged(ref _enablePrinters, value); }

        private bool? _enableRedirectCameras = false;
        public bool? EnableRedirectCameras { get => _enableRedirectCameras; set => SetAndNotifyIfChanged(ref _enableRedirectCameras, value); }

        private bool? _enableSmartCardsAndWinHello = false;
        public bool? EnableSmartCardsAndWinHello { get => _enableSmartCardsAndWinHello; set => SetAndNotifyIfChanged(ref _enableSmartCardsAndWinHello, value); }

        private bool? _enablePorts = false;
        public bool? EnablePorts { get => _enablePorts; set => SetAndNotifyIfChanged(ref _enablePorts, value); }

        public RdpConfig ToRdpConfig()
        {
            var a = RdpFileAdditionalSettings + $"\ndisableremoteappcapscheck:i:0";
            var rdpConfig = new RdpConfig(DisplayName, $"{this.Address}:{this.GetPort()}", 
                this.UserName, UnSafeStringEncipher.DecryptOrReturnOriginalString(Password),
                a);

            rdpConfig.AuthenticationLevel = 2;
            // RemoteApp has no local resource checkboxes. Use the same private
            // defaults as a new RDP profile. Explicit local .rdp options still apply.
            rdpConfig.KeyboardHook = 2;
            rdpConfig.AutoReconnectionEnabled = 1;

            rdpConfig.RemoteApplicationMode = 1;
            rdpConfig.RemoteApplicationName = RemoteApplicationName;
            rdpConfig.RemoteApplicationProgram = RemoteApplicationProgram;

            rdpConfig.UseMultimon = 1;


            if (this.AudioRedirectionMode == EAudioRedirectionMode.RedirectToLocal)
                rdpConfig.AudioMode = 0;
            else if (this.AudioRedirectionMode == EAudioRedirectionMode.LeaveOnRemote)
                rdpConfig.AudioMode = 1;
            else if (this.AudioRedirectionMode == EAudioRedirectionMode.Disabled)
                rdpConfig.AudioMode = 2;

            if (this.AudioQualityMode == EAudioQualityMode.Dynamic)
                rdpConfig.AudioQualityMode = 0;
            else if (this.AudioQualityMode == EAudioQualityMode.Medium)
                rdpConfig.AudioQualityMode = 1;
            else if (this.AudioQualityMode == EAudioQualityMode.High)
                rdpConfig.AudioQualityMode = 2;

            rdpConfig.Domain = Domain;
            rdpConfig.RedirectClipboard = EnableClipboard == true ? 1 : 0;
            rdpConfig.RedirectDrives = EnableDiskDrives == true ? 1 : 0;
            rdpConfig.DriveStoreDirect = (EnableDiskDrives == true, EnableRedirectDrivesPlugIn == true) switch
            {
                (true, true) => "*",
                (true, false) => string.Join(";", System.IO.DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.Name.TrimEnd('\\'))),
                (false, true) => "DynamicDrives",
                _ => ""
            };
            rdpConfig.AudioMode = AudioRedirectionMode switch
            {
                EAudioRedirectionMode.RedirectToLocal => 0,
                EAudioRedirectionMode.LeaveOnRemote => 1,
                EAudioRedirectionMode.Disabled => 2,
                _ => 0
            };
            rdpConfig.AudioCaptureMode = EnableAudioCapture == true ? 1 : 0;
            rdpConfig.RedirectPrinters = EnablePrinters == true ? 1 : 0;
            rdpConfig.CameraStoreDirect = EnableRedirectCameras == true ? "*" : "";
            rdpConfig.RedirectSmartCards = EnableSmartCardsAndWinHello == true ? 1 : 0;
            rdpConfig.RedirectComPorts = EnablePorts == true ? 1 : 0;
            return rdpConfig;
        }
        #region IDataErrorInfo

        [JsonIgnore]
        public override string this[string columnName]
        {
            get
            {
                switch (columnName)
                {
                    case nameof(RemoteApplicationName):
                        {
                            if (string.IsNullOrWhiteSpace(RemoteApplicationName))
                                return IoC.Translate(LanguageService.CAN_NOT_BE_EMPTY);
                            break;
                        }
                    case nameof(RemoteApplicationProgram):
                        {
                            if (string.IsNullOrWhiteSpace(RemoteApplicationProgram))
                                return IoC.Translate(LanguageService.CAN_NOT_BE_EMPTY);
                            break;
                        }
                    default:
                        {
                            return base[columnName];
                        }
                }
                return "";
            }
        }
        #endregion
        public override string GetHelpUrl()
        {
            return "https://1remote.github.io/usage/protocol/especial/remoteapp/";
        }
    }
}
