using System;
using System.Collections.Generic;
using System.Linq;

namespace DesktopCapture
{
    /// <summary>
    /// The device follower's decision, with no devices involved (so it can be checked on simulated events): given the
    /// devices in order of choice (AudioSources.MicCandidates / OutputCandidates — the chosen one, the default Windows set
    /// last, the defaults, any other; never VB-CABLE), returns the one to move to, or null to stay.
    /// • The best device that has not just failed to open wins; staying is fine when it is the current one and it works.
    /// • While a prompter phrase is being said (busy) a working microphone is kept: the phrase finishes on it and the
    ///   switch follows the release. A microphone that stopped working is replaced at once, phrase or not.
    /// </summary>
    internal static class DeviceFollow
    {
        public static string Choose(IReadOnlyList<string> candidates, string currentId, bool currentWorks, ICollection<string> unusable, bool busy)
        {
            if (busy && currentWorks)
            {
                return null;
            }

            string best = candidates.FirstOrDefault(id => !unusable.Contains(id));
            if (best == null)
            {
                return null;
            }

            if (currentWorks && string.Equals(best, currentId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return best;
        }
    }
}
