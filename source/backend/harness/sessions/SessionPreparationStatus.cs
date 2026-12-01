namespace Urd.Core.Sessions;

// A retained preparation state, or a conflict with another use of the identity.
internal enum SessionPreparationStatus { Prepared, Visible, Closed, Conflict }
