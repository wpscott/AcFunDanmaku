namespace AcFunDanmu.Enums
{
    public static class ImEnums
    {
        public const string PUSH_MESSAGE = "Push.Message";
        public const string PUSH_CHANNEL_MESSAGE = "Push.Channel.Message";
        public const string PUSH_GROUP_MESSAGE = "Push.Group.Message";
        public const string PUSH_SYNC_SESSION = "Push.SyncSession";
        public const string DATA_UPDATE = "Push.DataUpdate";
        public const string PUSH_CHANNEL_BASIC_INFO = "Push.Channel.BasicInfo.Changed";
        public const string PUSH_PASS_THROUGH = "Push.Message.PassThrough";

        // "Sesssion" (three s) is what the server actually sends. See ImcMessageType's sibling enum in AcFun's
        // own ImSdk bundle: e.PushSession="Push.Sesssion". One letter short and the push never matches.
        public const string PUSH_SESSION = "Push.Sesssion";
    }
}