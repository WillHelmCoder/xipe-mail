namespace eMail.Core.Constants;

public static class ImapResponses
{
    public const string Greeting = "* OK eMail IMAP4rev1 server ready";
    public const string Bye = "* BYE Server shutting down";
    public const string Capability = "* CAPABILITY IMAP4rev1 IDLE LITERAL+ ID NAMESPACE UIDPLUS MOVE";
}
