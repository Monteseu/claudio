using System.Collections.Generic;

public sealed class AgentModel
{
    public bool Hidden;
    public bool Busy;
    public bool ProducedOutput;
    public bool SuppressAbortMessage;

    public string LastPrompt = "";
    public readonly List<string> Attachments = new List<string>();
    public readonly List<(float due, string prompt)> Timers = new List<(float, string)>();
}
