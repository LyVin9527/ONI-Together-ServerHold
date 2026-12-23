namespace Shared.Commands
{
    /// <summary>
    /// Host: commands on a planet that is being rolled back in place. Its new state goes to the clients once, as the swap
    /// payload; construction sites, marks, priorities and settings that a command adds before a client has applied that
    /// payload are neither in it nor sent again, so host and client would stay different until the client reconnects.
    /// </summary>
    public static class SwapCommandGate
    {
        /// <param name="pendingAck">A client has not confirmed the last rollback of the cell's planet yet (that wait is bounded).</param>
        /// <param name="swapping">A planet is being replaced right now.</param>
        /// <param name="cellInRect">The cell lies on that planet.</param>
        public static bool ShouldRefuse(bool pendingAck, bool swapping, bool cellInRect)
            => pendingAck || (swapping && cellInRect);
    }

    /// <summary>
    /// Client: whether a local change may enter the command pipeline. A captured command leaves a frame later, when no
    /// guard around its cause is active any more, so it has to be stopped where it is captured.
    /// </summary>
    public static class CommandCaptureRules
    {
        /// <param name="inSwapScope">A live rollback is destroying or creating this planet's objects (they cancel their own orders).</param>
        /// <param name="applying">The change brings this client to the host's state.</param>
        public static bool MayCapture(bool inSwapScope, bool applying) => !inSwapScope && !applying;
    }
}
