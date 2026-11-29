namespace Bifrost.Core.Models
{
    public class ServerInfo
    {
        public string Name { get; set; } = "Project T.A.H.I.T.I.";
        public string SiteConfigUrl { get; set; } = "mhtahiti.com/SiteConfig.xml";
        public string NewsFeedUrl { get; set; } = string.Empty;
        public string PatchUrl { get; set; } = string.Empty;    // empty: this server has no game patches

        // The patch address for the default server. Admins fill this in before releasing the launcher,
        // so players who already have that server saved get updates without editing anything.
        public const string DefaultServerPatchUrl = "";

        public ServerInfo() { }

        public string EffectivePatchUrl()
        {
            if (string.IsNullOrWhiteSpace(PatchUrl) == false)
                return PatchUrl;

            bool isDefaultServer = string.Equals(SiteConfigUrl, new ServerInfo().SiteConfigUrl, StringComparison.OrdinalIgnoreCase);
            return isDefaultServer ? DefaultServerPatchUrl : string.Empty;
        }
    }
}
