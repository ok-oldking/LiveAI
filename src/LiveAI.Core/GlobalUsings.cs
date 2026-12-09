// Playwright for .NET reports driver timeouts as System.TimeoutException. The alias marks
// the places that expect a driver timeout rather than one of LiveAI's own deadlines.
global using PlaywrightTimeoutException = System.TimeoutException;
