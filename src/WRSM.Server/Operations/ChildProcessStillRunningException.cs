namespace WRSM.Server.Operations;

// A child process ran past its time limit and survived being killed, so it may still be writing to the install. Nothing may
// start the game from that folder until it is gone.
public sealed class ChildProcessStillRunningException : InvalidOperationException
{
    public ChildProcessStillRunningException(string message)
        : base(message)
    {
    }
}
