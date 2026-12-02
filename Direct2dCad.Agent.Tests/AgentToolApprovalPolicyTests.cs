using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Tests;

public sealed class AgentToolApprovalPolicyTests
{
    [Theory]
    [InlineData("close_document", """{"on_unsaved":"discard"}""", "DiscardUnsavedChanges")]
    [InlineData("close_document", """{"on_unsaved":"Discard"}""", "DiscardUnsavedChanges")]
    [InlineData("close_document", """{"on_unsaved":"save"}""", "OverwriteFile")]
    [InlineData("close_document", """{"on_unsaved":"save","file_path":"C:\\a.d2cad","overwrite":true}""", "OverwriteFile")]
    [InlineData("save_document", """{"file_path":"C:\\a.d2cad","overwrite":true}""", "OverwriteFile")]
    [InlineData("save_document", """{"file_path":"C:\\a.d2cad","overwrite":"true"}""", "OverwriteFile")]
    [InlineData("save_document", """{"file_path":"C:\\new.d2cad","interactive":false}""", "OverwriteFile")]
    [InlineData("save_document", """{"overwrite":false}""", "OverwriteFile")]
    [InlineData("export_dxf", """{"file_path":"C:\\a.dxf","overwrite":true,"allow_loss":true}""", "OverwriteFile")]
    [InlineData("export_dxf", """{"file_path":"C:\\a.dxf","interactive":false,"allow_loss":true}""", "OverwriteFile")]
    [InlineData("export_svg", """{"file_path":"C:\\a.svg","overwrite":true}""", "OverwriteFile")]
    [InlineData("export_pdf", """{"file_path":"C:\\a.pdf","overwrite":"true"}""", "OverwriteFile")]
    [InlineData("Export_PNG", """{"file_path":"C:\\a.png","overwrite":true,"expected_sha256":"00"}""", "OverwriteFile")]
    [InlineData("save_compatible_copy", """{"file_path":"C:\\b.d2cad","allow_loss":true}""", "ReplaceWithCompatibleCopy")]
    [InlineData("save_compatible_copy", """{"file_path":"C:\\b.d2cad","allow_loss":true,"overwrite":true}""", "ReplaceWithCompatibleCopy,OverwriteFile")]
    [InlineData("clear_recovery_copies", """{"confirm":true}""", "ClearRecoveryCopies")]
    [InlineData("set_application_settings", """{"settings":{"mcp":{"port":9000}}}""", "ChangeApplicationSettings")]
    public void Classify_RequiresApprovalForIrreversibleCalls(string name, string arguments, string expected)
    {
        var kinds = AgentToolApprovalPolicy.Classify(new AiToolCall("call-1", name, arguments));

        Assert.Equal(expected.Split(',').Select(Enum.Parse<AgentToolApprovalKind>), kinds);
    }

    [Theory]
    [InlineData("close_document", """{"on_unsaved":"cancel"}""")]
    [InlineData("close_document", """{"on_unsaved":"ask"}""")]
    [InlineData("close_document", "{}")]
    [InlineData("save_document", """{"file_path":"C:\\new.d2cad"}""")]
    [InlineData("export_dxf", """{"file_path":"C:\\a.dxf","allow_loss":true}""")]
    [InlineData("export_svg", """{"file_path":"C:\\a.svg"}""")]
    [InlineData("export_png", """{"file_path":"C:\\a.png","overwrite":false}""")]
    [InlineData("purge_unused", """{"confirm":true}""")]
    [InlineData("explode_entities", """{"entity_ids":[1]}""")]
    [InlineData("delete_layer", """{"layer":"Construction","delete_entities":true}""")]
    [InlineData("delete_entities", """{"entity_ids":[1,2,3]}""")]
    [InlineData("transfer_entities", """{"operation":"move","confirm":true}""")]
    [InlineData("get_application_settings", "{}")]
    [InlineData("close_document", "not json")]
    public void Classify_LetsUndoableAndHarmlessCallsRun(string name, string arguments)
    {
        Assert.Empty(AgentToolApprovalPolicy.Classify(new AiToolCall("call-1", name, arguments)));
    }
}
