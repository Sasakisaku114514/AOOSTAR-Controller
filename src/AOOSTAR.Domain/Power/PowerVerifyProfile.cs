namespace AOOSTAR.Domain.Power;

/// <summary>All profiles require the hardware transaction to succeed before returning success.</summary>
public enum PowerVerifyProfile
{
    /// <summary>Diagnostics also wait for all three delayed observations.</summary>
    Full = 0,
    /// <summary>Startup restore keeps its synchronous short verification window.</summary>
    Startup = 1,
    /// <summary>Return after commit. Observe subsequent firmware drift in the background.</summary>
    Interactive = 2,
    /// <summary>Explicit, temporary decrease of all limits which need changing. Never replay at boot.</summary>
    ReductionOnly = 3,
}
