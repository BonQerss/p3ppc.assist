using p3ppc.assist.Template.Configuration;
using System.ComponentModel;

namespace p3ppc.assist.Configuration;

public class Config : Configurable<Config>
{
    [DisplayName("Debug Mode")]
    [Description("Logs additional diagnostic information to the Reloaded-II console.")]
    [DefaultValue(false)]
    public bool DebugEnabled { get; set; } = false;
}

public class ConfiguratorMixin : ConfiguratorMixinBase
{
}
