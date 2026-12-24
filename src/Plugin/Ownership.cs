using System;

namespace StageTourEnhanced
{
    internal static class Ownership
    {
        public const uint AppId = 4452700;
        public enum State { Unknown, Owned, NotOwned }

        public static State Current { get; private set; } = State.Unknown;

        public static void Poll() { }

        public static bool Allowed
        {
            get { return true; }
        }
    }
}
