namespace Urd.Core.Preferences;

// A safe, actionable validation message for both session and preference routes.
internal sealed class LinkedDirectoryException(string message, Exception? cause = null) : ArgumentException(message, cause);
