using System;
using System.Diagnostics;
using System.Security;
using System.Text;
using System.Linq;
using ONKOS.Core.Notifications;

namespace ONKOS.UI
{
    internal static class WindowsToastNotifier
    {
        private const string AppUserModelId = "ONKOS.FileTransfer";

        public static bool IsSupported
        {
            get
            {
                try { return Environment.OSVersion.Version.Major >= 10; }
                catch { return false; }
            }
        }

        public static bool TryShow(NotificationRecord record)
        {
            if (!IsSupported || record == null)
                return false;

            try
            {
                string title = EscapeXml(string.IsNullOrWhiteSpace(record.Title) ? "ONKOS Transfer" : record.Title);
                string sender = EscapeXml(record.SenderOrTarget ?? string.Empty);
                string detail = EscapeXml(record.Detail ?? string.Empty);
                string body = string.Join(" · ", new[] { sender, detail }.Where(value => !string.IsNullOrWhiteSpace(value)));
                if (string.IsNullOrWhiteSpace(body))
                    body = "Tienes una nueva actividad en ONKOS Transfer.";

                string launch = string.Empty;
                if (!string.IsNullOrWhiteSpace(record.TargetPath))
                {
                    string activationUri = "onkostransfer://open?path=" + Uri.EscapeDataString(record.TargetPath);
                    launch = " launch=\"" + EscapeXml(activationUri) + "\"";
                }

                string xml =
                    "<toast" + launch + "><visual><binding template=\"ToastGeneric\">" +
                    "<text>" + title + "</text>" +
                    "<text>" + EscapeXml(body) + "</text>" +
                    "</binding></visual></toast>";

                string script =
                    "$ErrorActionPreference='Stop';" +
                    "[Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime] | Out-Null;" +
                    "[Windows.Data.Xml.Dom.XmlDocument,Windows.Data.Xml.Dom.XmlDocument,ContentType=WindowsRuntime] | Out-Null;" +
                    "$doc=New-Object Windows.Data.Xml.Dom.XmlDocument;" +
                    "$doc.LoadXml($env:ONKOS_TOAST_XML);" +
                    "$toast=[Windows.UI.Notifications.ToastNotification]::new($doc);" +
                    "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('" + AppUserModelId + "').Show($toast);";

                string encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                var start = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + encodedScript,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                start.EnvironmentVariables["ONKOS_TOAST_XML"] = xml;

                using (Process process = Process.Start(start))
                {
                    if (process == null)
                        return false;

                    // Process.Start only confirms PowerShell was launched, not that
                    // Windows accepted the toast. Wait for the script result so the
                    // caller can show the in-app fallback if native toast failed.
                    if (!process.WaitForExit(5000))
                    {
                        try { process.Kill(); } catch { }
                        return false;
                    }

                    return process.ExitCode == 0;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string EscapeXml(string value)
        {
            return SecurityElement.Escape(value ?? string.Empty) ?? string.Empty;
        }
    }

}