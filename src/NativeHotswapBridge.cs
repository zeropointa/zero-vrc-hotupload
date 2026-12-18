using System;
using System.Runtime.InteropServices;
using System.Text;

static class NativeHotswapBridge
{
    public sealed class CabRewriteResult
    {
        public bool Success;
        public bool AlgorithmUnverified;
        public bool StaleNativeLibrary;
        public string Error;
        public string Summary;
        public int CabReplacements;
    }

    [DllImport("HotUploadNative.dll", ExactSpelling = true, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    static extern int hu_rewrite_cab_names_file(
        string rawPath, string cabOverride, int randomizeCab, string preferredAvatarId,
        [Out] StringBuilder summary, int summaryCapacity, out int cabReplacements);

    [DllImport("HotUploadNative.dll", ExactSpelling = true, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    static extern int hu_rewrite_cab_names_file_ex(
        string rawPath, string cabOverride, int randomizeCab, string preferredAvatarId,
        string previousBundleName, int strictAssociation,
        [Out] StringBuilder summary, int summaryCapacity, out int cabReplacements);

    [DllImport("HotUploadNative.dll", ExactSpelling = true, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    static extern int hu_compute_cab_for_bundle(
        string bundleName, [Out] StringBuilder cab, int cabCapacity);

    public static CabRewriteResult RewriteCabNamesInFile(
        string rawPath, string cabOverride, bool randomizeCab, string preferredAvatarId)
    {
        return RewriteCabNamesInFile(rawPath, cabOverride, randomizeCab, preferredAvatarId, null, false);
    }

    public static CabRewriteResult RewriteCabNamesInFile(
        string rawPath, string cabOverride, bool randomizeCab, string preferredAvatarId,
        string previousBundleName, bool strictAssociation)
    {
        int count;
        int result;
        var stale = false;
        var cabOverrideArg = string.IsNullOrWhiteSpace(cabOverride) ? null : cabOverride;
        var preferredArg = string.IsNullOrWhiteSpace(preferredAvatarId) ? null : preferredAvatarId;
        var summary = new StringBuilder(4096);

        if (string.IsNullOrWhiteSpace(previousBundleName))
        {
            result = hu_rewrite_cab_names_file(rawPath, cabOverrideArg, randomizeCab ? 1 : 0,
                preferredArg, summary, summary.Capacity, out count);
        }
        else
        {
            try
            {
                result = hu_rewrite_cab_names_file_ex(rawPath, cabOverrideArg, randomizeCab ? 1 : 0,
                    preferredArg, previousBundleName, strictAssociation ? 1 : 0,
                    summary, summary.Capacity, out count);
            }
            catch (EntryPointNotFoundException)
            {
                // An older HotUploadNative.dll without the verifying entry point is on disk:
                // fall back to the pre-verification behaviour but say so in the summary.
                stale = true;
                summary = new StringBuilder(4096);
                result = hu_rewrite_cab_names_file(rawPath, cabOverrideArg, randomizeCab ? 1 : 0,
                    preferredArg, summary, summary.Capacity, out count);
            }
        }

        var detail = summary.ToString();
        if (stale) detail = "(stale HotUploadNative.dll: CAB association not verified) " + detail;
        return new CabRewriteResult
        {
            Success = result == 0,
            AlgorithmUnverified = result == 11,
            StaleNativeLibrary = stale,
            Error = result == 0 ? "" : MapError(result, detail),
            Summary = detail,
            CabReplacements = count
        };
    }

    /// <summary>
    /// 由 assetBundleName 推出应有的 CAB 名。原生库够新就用原生实现，
    /// 否则用托管侧的同一套规则兜底——没重编原生库的用户同样能拿到校验能力。
    /// </summary>
    public static string ComputeCabNameForBundle(string bundleName)
    {
        if (string.IsNullOrEmpty(bundleName)) return null;
        var buffer = new StringBuilder(64);
        try
        {
            if (hu_compute_cab_for_bundle(bundleName, buffer, buffer.Capacity) == 0)
                return buffer.ToString();
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return CabNaming.DeriveCabName(bundleName);
        }
    }

    /// <summary>原生库是否带校验/派生导出（决定是否走快速路径）。</summary>
    public static bool HasVerifyingExports()
    {
        var buffer = new StringBuilder(64);
        try
        {
            return hu_compute_cab_for_bundle("probe", buffer, buffer.Capacity) == 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static string MapError(int code, string detail)
    {
        if (!string.IsNullOrEmpty(detail)) return detail;
        if (code == 5) return "Failed to read raw bundle.";
        if (code == 6) return "Failed to write raw bundle.";
        if (code == 7) return "Invalid CAB override.";
        if (code == 9) return "AssetBundle/CAB association is ambiguous.";
        if (code == 11) return "CAB association could not be verified for this package.";
        return "Native patch failed (" + code + ").";
    }
}
