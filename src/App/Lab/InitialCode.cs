namespace DotNetLab.Lab;

internal sealed record InitialCode
{
    public static readonly InitialCode CSharp = new("Program.cs", """
        using System;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Diagnostics;
        using System.Diagnostics.CodeAnalysis;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;

        class Program
        {
            static void Main()
            {
                Console.WriteLine("Hello.");
            }
        }

        """.ReplaceLineEndings());

    public static readonly InitialCode VisualBasic = new("Program.vb", """
        Imports Microsoft.VisualBasic
        Imports System
        Imports System.Collections.Generic
        Imports System.Collections.Immutable
        Imports System.Diagnostics
        Imports System.Diagnostics.CodeAnalysis
        Imports System.Linq
        Imports System.Threading
        Imports System.Threading.Tasks

        Module Program
            Sub Main()
                Console.WriteLine("Hello.")
            End Sub
        End Module

        """.ReplaceLineEndings());

    public static readonly InitialCode Razor = new("TestComponent.razor", """
        <div>@Param</div>
        @if (Param == 0)
        {
            <TestComponent Param="1" />
        }

        @code {
            [Parameter] public int Param { get; set; }
        }

        """.ReplaceLineEndings());

    // https://github.com/dotnet/aspnetcore/blob/036ec9ec2ffbfe927f9eb7622dfff122c634ccbb/src/ProjectTemplates/Web.ProjectTemplates/content/BlazorWeb-CSharp/BlazorWeb-CSharp/Components/_Imports.razor
    public static readonly InitialCode RazorImports = new("_Imports.razor", """
        @using System.Net.Http
        @using System.Net.Http.Json
        @using Microsoft.AspNetCore.Components.Authorization
        @using Microsoft.AspNetCore.Components.Forms
        @using Microsoft.AspNetCore.Components.Routing
        @using Microsoft.AspNetCore.Components.Web
        @using static Microsoft.AspNetCore.Components.Web.RenderMode
        @using Microsoft.AspNetCore.Components.Web.Virtualization
        @using Microsoft.JSInterop

        """.ReplaceLineEndings());

    public static readonly InitialCode Cshtml = new("TestPage.cshtml", """
        @page
        @using System.ComponentModel.DataAnnotations
        @model PageModel
        @addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers

        <form method="post">
            Name:
            <input asp-for="Customer.Name" />
            <input type="submit" />
        </form>

        @functions {
            public class PageModel
            {
                public Customer Customer { get; set; } = new();
            }

            public class Customer
            {
                public int Id { get; set; }

                [Required, StringLength(10)]
                public string Name { get; set; } = "";
            }
        }

        """.ReplaceLineEndings());

    // IMPORTANT: Keep in sync with `Compiler.Compile`.
    public static readonly InitialCode Configuration = new(CompiledAssembly.ConfigurationFileName, """
        // 💡 TIP: Instead of this, you can use directives in C# files directly (or Add > Directives), for example:
        //   #:property Configuration=Debug

        Config.CSharpParseOptions(options => options
            .WithLanguageVersion(LanguageVersion.Preview)
            .WithPreprocessorSymbols("DEBUG")
            .WithFeatures(
            [
                new("use-roslyn-tokenizer", "true"),
                new("FileBasedProgram", "true"),
            ])
        );

        Config.CSharpCompilationOptions(options => options
            .WithAllowUnsafe(true)
            .WithNullableContextOptions(NullableContextOptions.Enable)
            .WithOptimizationLevel(OptimizationLevel.Debug)
            .WithSpecificDiagnosticOptions(
            [
                new("CS1701", ReportDiagnostic.Suppress),
                new("CS1702", ReportDiagnostic.Suppress),
            ])
        );

        Config.EmitOptions(options => options
            .WithEmitMetadataOnly(false)
        );

        """);

    public static readonly InitialCode Directives = new("Directives.cs", """
        #:property AllowUnsafeBlocks=true
        #:property Configuration=Debug
        #:property Features=use-roslyn-tokenizer;FileBasedProgram
        #:property ImplicitUsings=disable
        #:property LangVersion=preview
        #:property Nullable=enable
        // 💡 TIP: More directives are supported, you can discover them via IDE suggestions.

        """);

    public InitialCode(string suggestedFileName, string textTemplate)
    {
        SuggestedFileName = suggestedFileName;
        TextTemplate = textTemplate;
    }

    public string SuggestedFileName { get; }
    public string TextTemplate { get; }

    public string SuggestedFileNameWithoutExtension => Path.GetFileNameWithoutExtension(SuggestedFileName);
    public string SuggestedFileExtension => Path.GetExtension(SuggestedFileName);

    public string GetFinalFileName(string suffix)
    {
        return string.IsNullOrEmpty(suffix)
            ? SuggestedFileName
            : SuggestedFileNameWithoutExtension + suffix + SuggestedFileExtension;
    }

    public InputCode ToInputCode(string? finalFileName = null)
    {
        finalFileName ??= SuggestedFileName;

        return new()
        {
            FileName = finalFileName,
            Text = finalFileName == SuggestedFileName
                ? TextTemplate
                : TextTemplate.Replace(
                    SuggestedFileNameWithoutExtension,
                    Path.GetFileNameWithoutExtension(finalFileName),
                    StringComparison.Ordinal),
        };
    }

    public SavedState ToSavedState()
    {
        return SavedState.Initial with
        {
            Inputs = [ToInputCode()],
        };
    }
}
