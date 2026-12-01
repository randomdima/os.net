namespace OsNet.Power
{
    public enum PowerAction
    {
        PowerOff,
        Reboot,
        /// <summary>Starts the nucleus a reload prepared (Remote-Diagnostics-Plan.md A4) in place of this one.</summary>
        Reload,
    }

    /// <summary>Stops the system: the host stops its services, then the machine powers off or restarts.</summary>
    public interface IPowerControl
    {
        /// <summary>Starts an orderly stop and returns; the action happens once every hosted service has stopped.</summary>
        void Request(PowerAction action);
    }
}
