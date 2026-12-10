using System.Security.Cryptography;
using System.Text;
using XIVLauncher.Core.Constants;

namespace XIVLauncher.GamePatch;

public static class CDNLinkSigner
{
    public static Uri Sign
    (
        Uri uri
    ) =>
        // CN 去重（2026-12-11）：签名实现收敛到 SdoSignedDownloader.SignUrl
        new(Patching.SdoFileDownload.SdoSignedDownloader.SignUrl(uri.AbsoluteUri, SdoInfos.CDN_KEY));
}
