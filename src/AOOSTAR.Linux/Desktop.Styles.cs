namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private const string Styles = """
        window, viewport, #night { background-color: #0b0f16; }
        #night #dialogContent, #night #dialogContent box { background: #0b0f16; }
        #day #dialogContent, #day #dialogContent box { background: #f2f6fc; }
        #dialogContent #section { margin-bottom: 10px; }
        #dialogContent > label { margin-bottom: 14px; }
        #dialogContent button { margin: 4px; }
        #night #dialogContent combobox button, #night #dialogContent combobox cellview, #night #dialogContent combobox arrow { color: #ebf5fb; }
        #day #dialogContent combobox button, #day #dialogContent combobox cellview, #day #dialogContent combobox arrow { color: #102832; }
        #night #dialogContent entry:focus, #day #dialogContent entry:focus { border-color: #25bfb5; box-shadow: none; }
        label { font-size: 14px; color: #e9f0fa; }
        button { background: #163339; border: 1px solid transparent; min-width: 60px; border-radius: 8px; padding: 7px 10px; box-shadow: none; text-shadow: none; }
        button:hover { background: #20474d; }
        button:focus { outline-color: #44b5b1; }
        button label { font-size: 13px; font-weight: bold; color: #53e4de; }
        #copy { min-width: 98px; }
        #choice { min-width: 162px; }
        #optionValue { min-width: 88px; padding: 5px 8px; }
        #option { padding: 6px 0; border-top: 1px solid #233243; }
        #day #option { border-color: #dbe4ef; }
        #sidebar { background: #0e151f; border-right: 1px solid #253243; padding: 16px 14px; }
        #brand { margin: 10px 0 20px; }
        #group { color: #92a5bc; font-weight: bold; font-size: 12px; margin: 18px 10px 8px; }
        #nav, #selected { padding: 10px 14px; border-left: 3px solid transparent; min-height: 22px; }
        #nav, #arrow { background: transparent; }
        #nav:hover, #arrow:hover { background: #1a2634; }
        #nav label { color: #97abc2; font-size: 15px; font-weight: normal; }
        #selected { border-left-color: #51ded9; background: #163339; }
        #selected label { color: #51ded9; font-size: 15px; }
        #rule { border-top: 1px solid #253243; margin: 9px 0; }
        #top { padding: 20px 28px; }
        #title { font-size: 24px; font-weight: bold; }
        #status { color: #54e4dd; font-size: 13px; margin-right: 10px; }
        #content { padding: 4px 28px 26px; }
        #hero { background-color: #102839; border-radius: 16px; }
        #intro { margin-left: 26px; }
        #hero #modelButton { background: transparent; padding: 0; min-height: 18px; }
        #hero #modelButton label, #day #hero #modelButton label { color: #54e4dd; font-size: 14px; }
        #hero #modelButton:hover { background: #1b4755; }
        #modelRow { padding: 9px 14px; background: #141e2a; border-radius: 10px; }
        entry { background: #0c141f; color: #e9f0fa; border: 1px solid #36485d; border-radius: 8px; padding: 5px 12px; }
        #day entry, #day #modelRow { background: white; color: #152232; border-color: #dbe4ef; }
        #mode, #modeSelected { min-height: 35px; background: #0c131e; border: 1px solid #29384b; }
        #mode label { color: #bdd0e5; }
        #mode:hover { background: #20333e; }
        #modeSelected { background: #15383e; border-color: #42d9d4; }
        #profileBar { padding-top: 14px; border-top: 1px solid #2b3849; }
        #day #profileBar { border-color: #dae4ed; }
        #night #profileBar #deleteProfile label { color: #ffb5a9; }
        #day #profileBar #deleteProfile label { color: #9d3232; }
        #night #applyCurve, #day #applyCurve { background: #51dfd7; }
        #night #applyCurve label, #day #applyCurve label { color: #08252a; }
        #night #applyCurve:hover, #day #applyCurve:hover { background: #79ebe6; }
        #day #modeSelected { background: #daf4f0; border-color: #098b85; }
        scale trough { min-height: 5px; background: #374a60; }
        scale highlight { background: #43d6cf; }
        scale slider { background: #57ded5; border-color: #2aa69c; }
        #modeSelected:disabled { background: #15383e; border-color: #42d9d4; opacity: 1; }
        #modeSelected:disabled label { color: #58f2ea; opacity: 1; }
        #day #mode { background: #edf2f9; border-color: #dbe4ef; }
        #day #modeSelected:disabled { background: #daf4f0; border-color: #098b85; }
        #day #modeSelected:disabled label { color: #006762; }
        #mini { background: transparent; }
        #dashboard { background: #0b101b; }
        #dashboard #panelBody { padding: 16px 24px; }
        #dashboard #panelClock { font-size: 33px; font-weight: bold; color: #f2f7ff; }
        #dashboard #panelMetric { font-size: 32px; font-weight: bold; }
        #dashboard #panelName { color: #b2c5da; font-size: 16px; }
        #dashboard #panelFoot { padding: 13px 4px; background: #151f30; border-radius: 12px; }
        #dashboard #panelFoot label { font-size: 19px; font-weight: bold; }
        #miniOpaque { background: #101d2b; }
        #miniButton { background: #101d2b; border: 1px solid #31c9c5; border-radius: 22px; min-width: 118px; min-height: 26px; padding: 7px 16px; }
        #miniButton label { font-size: 15px; color: #65f3eb; }
        #compactButton { margin-top: 9px; padding: 9px 6px; }
        #hero #processor { color: #f7fbff; font-size: 26px; font-weight: bold; }
        #hero #sub { color: #a9c4d2; font-size: 14px; }
        #hero #heroButton { background: #1b4755; padding: 7px 15px; }
        #hero #heroButton:hover { background: #286372; }
        #hero #heroButton label { color: #52e4de; }
        #card { padding: 18px 21px; background-color: #141e2a; border: 1px solid #253346; border-radius: 15px; }
        #key { color: #9baec3; }
        #reading, #section { font-weight: bold; font-size: 16px; }
        #big { font-size: 40px; font-weight: bold; }
        #metric { font-size: 28px; font-weight: bold; }
        #ring { font-size: 22px; font-weight: bold; }
        #row { padding: 10px 0; border-top: 1px solid #233243; }
        #arrow { min-width: 26px; min-height: 26px; padding: 0; }
        #arrow label { color: #99adc5; font-size: 20px; }
        progressbar trough, progressbar progress { min-height: 7px; border: none; border-radius: 8px; background: #263547; }
        progressbar progress { background: #73afff; }
        #day, #day viewport { background-color: #f2f6fc; }
        #day label { color: #152232; }
        #day #sidebar, #day #card { background-color: #ffffff; border-color: #dbe4ef; }
        #day #key, #day #group, #day #nav label, #day #arrow label { color: #53677d; }
        #day #status, #day button label, #day #selected label { color: #00746e; }
        #day button, #day #selected { background-color: #daf4f0; }
        #day button:hover { background-color: #c0ebe5; }
        #day #nav, #day #arrow { background-color: transparent; }
        #day #nav:hover, #day #arrow:hover { background-color: #eaf3fa; }
        #day #row, #day #rule { border-color: #dbe4ef; }
        #day progressbar trough { background: #dce6f1; }
        #compact #top { padding: 10px 20px; }
        #compact #title { font-size: 20px; }
        #compact #content { padding: 0 20px 10px; }
        #compact #nav, #compact #selected { padding: 5px 14px; }
        #compact #option { padding: 2px 0; }
        #compact #optionValue { min-width: 70px; padding: 4px 5px; }
        #compact #top button { min-width: 48px; padding: 5px 7px; }
        #compact #compactButton { margin-top: 4px; padding: 5px; }
        #compact #sidebar { padding: 9px 14px; }
        #compact #group { margin: 9px 10px 5px; }
        #compact #brand { margin: 6px 0 10px; }
        #compact #card { padding: 6px 13px; }
        #compact #row { padding: 7px 0; }
        #compact #intro { margin-left: 18px; }
        #compact #hero #processor { font-size: 19px; }
        #compact #hero #sub { font-size: 12px; }
        #compact #hero #heroButton { padding: 4px 8px; }
        #compact #big { font-size: 29px; }
        #compact #ring { font-size: 17px; }
        #compact #metric { font-size: 22px; }
        #compact #reading, #compact #section { font-size: 14px; }
        #compact #key { font-size: 12px; }
        #fanHeading { font-size: 21px; font-weight: bold; }
        #fanA, #fanB, #curveTarget { font-size: 18px; font-weight: bold; color: #ad97ff; }
        #curveDot, #targetDot { font-size: 10px; color: #ac96ff; }
        #day #targetDot { color: #6947ad; }
        #curveDot, #fanA { color: #4be3dc; }
        #day #curveDot, #day #fanA { color: #007d77; }
        #day #fanB, #day #curveTarget { color: #6847ad; }
        #curvePanel { background: #0b1018; padding: 15px 15px 7px; border-radius: 13px; }
        #day #curvePanel { background: #f1f6fb; }
        #fanTab, #step, #fanTake { min-width: 112px; min-height: 30px; background: #0b1018; border: 1px solid #29384b; }
        #fanTab label, #step label { color: #e9f0fa; }
        #step { min-width: 27px; padding: 5px 6px; }
        #fanTab:hover, #step:hover { background: #20333e; }
        #day #fanTab, #day #step { background: #edf2f9; border-color: #dbe4ef; }
        #fanTake { background: #15383e; border-color: #42d9d4; }
        #day #fanTake { background: #daf4f0; border-color: #098b85; }
        #profileBar #applyCurve { min-width: 134px; }
        #profileBar button:disabled, #fanTools button:disabled { opacity: .43; }
        #profileBar #applyCurve:disabled { background: #0c131e; border: 1px solid #29384b; }
        #profileBar #applyCurve:disabled label { color: #bdd0e5; }
        #day #profileBar #applyCurve:disabled { background: #e6eff6; border-color: #bcc9db; }
        #day #profileBar #applyCurve:disabled label { color: #42556e; }
        #fanTools #mode { min-width: 42px; min-height: 29px; }
        #compact #fanTools #mode { min-width: 29px; min-height: 22px; padding: 4px; }
        #compact #fanTools label { font-size: 12px; }
        #compact #fanHeading { font-size: 17px; }
        #compact #fanA, #compact #fanB, #compact #curveTarget { font-size: 15px; }
        #compact #curvePanel { padding: 8px 8px 2px; }
        #compact #fanTab, #compact #fanTake { min-width: 84px; }
        #compact #step { min-width: 15px; min-height: 20px; }
        #compact #mode, #compact #modeSelected { min-height: 24px; }
        #powerPanel { padding: 21px 25px; background: #141e2a; border: 1px solid #253346; border-radius: 15px; }
        #powerHeader { margin-bottom: 21px; }
        #powerTitle { font-size: 22px; font-weight: bold; }
        #powerWatts, #powerTemp { font-size: 21px; font-weight: bold; color: #53e4de; }
        #powerTemp { color: #ae90ff; }
        #powerModes button { min-width: 0; min-height: 52px; padding: 10px; background: #0b1018; border: 1px solid #263447; border-radius: 12px; }
        #powerModes button:hover, #powerRestore:hover { background: #1b2938; }
        #powerModes label { color: #e9f0fa; font-size: 17px; }
        #powerModes #smallTierName { font-size: 14px; }
        #powerModes #quietTile { border-color: #70adff; background: #202e45; }
        #powerModes #balancedTile, #powerModes #customTile { border-color: #53e4de; background: #1b383f; }
        #powerModes #performanceTile { border-color: #ae90ff; background: #2c2843; }
        #powerModes #editTile { border-color: #53e4de; }
        #powerStatus { margin-top: 20px; padding: 11px 16px; background: #163339; border-radius: 8px; }
        #powerRestore, #wattEditor { margin-top: 10px; padding: 16px 20px; border-radius: 13px; background: #0b1018; }
        #powerRestore #reading { color: #e9f0fa; font-size: 16px; }
        #powerRestore #key { font-weight: normal; }
        #powerLink, #day #powerLink { background: transparent; padding: 7px 0; }
        #powerLink:hover label { text-decoration-line: underline; }
        #wattEditor spinbutton { background: #141e2a; color: #e9f0fa; border: 1px solid #263447; }
        #wattEditor spinbutton button { min-width: 20px; padding: 3px; color: #53e4de; }
        #wattEditor scale trough { background: #324459; border: none; }
        #wattEditor scale highlight, #wattEditor #applyCurve { background: #53e4de; border: none; }
        #wattEditor #applyCurve label { color: #071a23; }
        #day #powerPanel, #day #wattEditor spinbutton { background: #ffffff; border-color: #dbe4ef; }
        #day #powerWatts, #day #wattEditor spinbutton button { color: #007e77; }
        #day #powerTemp { color: #7149c2; }
        #day #powerModes button, #day #wattEditor, #day #powerRestore { background: #f1f6fb; border-color: #dbe4ef; }
        #day #powerModes button:hover, #day #powerRestore:hover { background: #e5eef8; }
        #day #powerModes label, #day #powerRestore #reading, #day #wattEditor spinbutton { color: #152232; }
        #day #wattEditor scale trough { background: #ccd9e8; }
        #day #wattEditor scale highlight { background: #007e77; }
        #day #powerModes #quietTile { border-color: #266bcc; background: #e1efff; }
        #day #powerModes #balancedTile, #day #powerModes #customTile { border-color: #007e77; background: #daf4f0; }
        #day #powerModes #performanceTile { border-color: #7149c2; background: #eee9ff; }
        #day #powerModes #editTile { border-color: #007e77; }
        #day #powerStatus { background: #e6f6f5; }
        #compact #powerPanel { padding: 14px 16px; }
        #compact #powerTitle, #compact #powerWatts, #compact #powerTemp { font-size: 18px; }
        #compact #powerHeader { margin-bottom: 13px; }
        #compact #powerModes button { min-height: 42px; padding: 6px 4px; }
        #compact #powerModes #tierName { font-size: 14px; }
        #compact #powerModes #smallTierName { font-size: 13px; }
        #compact #powerRestore, #compact #wattEditor { padding: 9px 14px; }
        #compact #powerStatus { margin-top: 13px; padding: 8px 14px; }
        """;
}
