// lets the screenshot tool (tools/SkinShots) fill the windows with demo content
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SkinShots")]
// the scenario tests (tests/TiroliaDJ.UiTests) drive the real windows; they read the engine for their virtual sound card
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TiroliaDJ.UiTests")]
