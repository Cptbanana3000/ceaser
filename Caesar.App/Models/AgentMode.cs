namespace Caesar.App.Models;

/// <summary>
/// Operating modes modeled after OpenAI Skydive and Caesar.
/// </summary>
public enum AgentMode
{
    /// <summary>Full autonomous mouse/keyboard execution with safety gate for destructive actions.</summary>
    Drive,

    /// <summary>Skydive teaching mode: never clicks or types; circles buttons and talks you through each step.</summary>
    Guide,

    /// <summary>Simulates and previews planned clicks/actions on the overlay without sending real input.</summary>
    DryRun,

    /// <summary>Prompts for explicit approval before every mouse, keyboard, shell, or Blender action.</summary>
    ConfirmAll
}
