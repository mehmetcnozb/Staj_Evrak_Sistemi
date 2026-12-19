namespace StajEvrakSistemi.Web;

public static class ExceptionMessages
{
    /// <summary>
    /// Kullanıcıya gösterilecek hata metni. ArgumentException iletisine .NET'in eklediği
    /// " (Parameter 'application')" gibi teknik ek kaldırılır.
    /// </summary>
    public static string UserMessage(this Exception error)
    {
        string message = error.Message;
        if (error is ArgumentException { ParamName: { } name })
            message = message.Replace($" (Parameter '{name}')", "", StringComparison.Ordinal);
        return message;
    }
}
