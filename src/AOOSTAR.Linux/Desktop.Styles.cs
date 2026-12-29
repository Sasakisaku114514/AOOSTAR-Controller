namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private const string Styles = """
        window, viewport { background-color: #0b0f16; }
        label { font-size: 14px; color: #e9f0fa; }
        button { background: #163339; border: 1px solid transparent; min-width: 60px; border-radius: 8px; padding: 7px 10px; box-shadow: none; text-shadow: none; }
        button:hover { background: #20474d; }
        button label { font-size: 13px; font-weight: bold; color: #53e4de; }
        #copy { min-width: 98px; }
        #choice { min-width: 162px; }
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
        #hero #model { color: #54e4dd; font-size: 14px; font-weight: bold; }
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
        #compact #top { padding: 12px 20px; }
        #compact #title { font-size: 20px; }
        #compact #content { padding: 0 20px 14px; }
        #compact #group { margin: 9px 10px 5px; }
        #compact #brand { margin: 6px 0 10px; }
        #compact #card { padding: 10px 13px; }
        #compact #intro { margin-left: 18px; }
        #compact #hero #processor { font-size: 19px; }
        #compact #hero #sub { font-size: 12px; }
        #compact #hero #heroButton { padding: 4px 8px; }
        #compact #big { font-size: 29px; }
        #compact #ring { font-size: 17px; }
        #compact #metric { font-size: 22px; }
        #compact #reading, #compact #section { font-size: 14px; }
        #compact #key { font-size: 12px; }
        """;
}
