namespace Desktop;

/// <summary>An app chosen on the home screen, with the command line to start it by: its name, or the line typed ("triangle 3").</summary>
public readonly record struct HomeChoice(AppEntry App, string CommandLine);
