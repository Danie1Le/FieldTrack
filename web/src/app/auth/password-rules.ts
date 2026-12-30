/**
 * What the API asks of every password (ASP.NET Core Identity's defaults), as the pages that set one say it.
 * UserTests in the integration tests compares this text with the API's settings.
 */
export const passwordRules = 'At least 6 characters, with an upper-case letter, a lower-case letter, a digit and a symbol.';
