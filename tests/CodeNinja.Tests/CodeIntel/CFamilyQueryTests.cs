using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

public sealed class CFamilyQueryTests
{
    [Theory]
    [InlineData("api.h")]
    [InlineData("api.hpp")]
    public void HeadersIndexMacrosTypesAndPrototypesButNotGuardsFieldsOrParameters(string path)
    {
        const string source = """
            #ifndef API_H
            #define API_H
            #include <stddef.h>
            #define LIMIT 32
            #define SCALE(x) ((x) * LIMIT)
            typedef unsigned Id;
            typedef void (*Callback)(Id value);
            struct Item { Id id; };
            union Number { int i; float f; };
            enum State { Ready, Done };
            void submit(Callback callback, struct Item *item);
            #endif

            """;
        var captures = CheckDefinitions(path, source, "macro LIMIT", "macro SCALE", "type Id", "type Callback",
            "class Item", "class Number", "type State", "function submit");
        var macro = Assert.Single(captures, c => c.Name == "SCALE");
        Assert.Equal(4, macro.NodeRange.Start.Line);
        Assert.Equal(5, macro.NodeRange.End.Line);
        Assert.Equal(0, macro.NodeRange.End.Column);
    }

    [Theory]
    [InlineData("api.h")]
    [InlineData("api.hpp")]
    public void NestedTypedefsAndCommentedUnionsKeepOnlyTheirDeclaredNames(string path)
    {
        const string source = """
            typedef void *(*Alloc)(size_t n);
            typedef int **IntPtrPtr;
            typedef int (*FnArr[4])(int);
            union Standalone { int a; } /* comment */ ;
            union WithValue { int b; } /* comment */ item;
            """;
        CheckDefinitions(path, source, "type Alloc", "type IntPtrPtr", "type FnArr", "class Standalone", "class WithValue");
    }

    [Fact]
    public void CDeclaratorAndCallRangesExcludeTheBodyAndKeepUtf16Positions()
    {
        const string source = "// example\r\n/* 😀 */ int run(\r\n    struct Reader *r) {\r\n    int local = r->read();\r\n    return convert(local);\r\n}";
        var captures = CheckDefinitions("reader.c", source, "function run");
        var run = Assert.Single(captures, c => c.Name == "run");
        Assert.Equal(new SourceLocation(source.IndexOf("run", StringComparison.Ordinal), 1, "/* 😀 */ int ".Length), run.NameRange.Start);
        Assert.Equal("run(\r\n    struct Reader *r)", source[run.NodeRange.Start.Offset..run.NodeRange.End.Offset]);
        var read = Assert.Single(captures, c => c.CaptureName == "reference.call" && c.Name == "read");
        Assert.Equal("r->read()", source[read.NodeRange.Start.Offset..read.NodeRange.End.Offset]);
        Assert.Single(captures, c => c.CaptureName == "reference.call" && c.Name == "convert");
    }

    [Fact]
    public void CppHeaderProjectsEachMemberOnceAsAMethod()
    {
        const string source = """
            namespace net::io {
                using Id = int;
                template<class T> class Box {
                    T value;
                public:
                    Box();
                    ~Box();
                    T operator()() const { return value; }
                    void set(T next);
                };
            }
            """;
        CheckDefinitions("box.hpp", source, "namespace net::io", "type Id", "class Box",
            "method Box", "method ~Box", "method operator()", "method set");
    }

    [Fact]
    public void CppMemberTemplatesAndIndirectReturnOperatorsProjectAsMethodsButFriendsStayFunctions()
    {
        const string source = """
            class Box {
                template<class T> void set(T next) {}
                template<class T> T get() const;
                template<class T> T* find();
                Box* operator->();
                int& operator[](int i) { return data[i]; }
                friend bool operator==(const Box&, const Box&);
            };
            template<class T> T* lookup(T value);
            """;
        CheckDefinitions("box.hpp", source, "class Box", "method set", "method get", "method find", "method operator->", "method operator[]", "function operator==", "function lookup");
    }

    [Fact]
    public void CppNestedScopesKeepTheLeafNameAndFullDeclaratorOrCallRange()
    {
        const string source = """
            void a::b::Sub::run() {}
            template<typename T> void a::b::Wrap<T>::inner() {
                a::b::Sub::run();
                a::b::c::deep_call();
                a::b::c::d::e::invoke<T>();
            }
            int& a::b::c::d::Box::operator[](int i) { return data[i]; }
            """;
        var captures = CheckDefinitions("box.cpp", source, "method run", "method inner", "method operator[]");
        var inner = Assert.Single(captures, c => c.CaptureName == "definition.method" && c.Name == "inner");
        Assert.Equal("a::b::Wrap<T>::inner()", source[inner.NodeRange.Start.Offset..inner.NodeRange.End.Offset]);
        var calls = captures.Where(c => c.CaptureName == "reference.call").ToArray();
        Assert.Equal(["run", "deep_call", "invoke"], calls.Select(c => c.Name));
        Assert.Equal("a::b::Sub::run()", source[calls[0].NodeRange.Start.Offset..calls[0].NodeRange.End.Offset]);
    }

    [Fact]
    public void CppQualifiedMethodsAndCallsUseTheUnqualifiedName()
    {
        const string source = """
            template<class T> void Box<T>::set(T next) { value = std::move(next); }
            void app::Widget::run() { box.set(42); }
            """;
        var captures = CheckDefinitions("box.cpp", source, "method set", "method run");
        var run = Assert.Single(captures, c => c.CaptureName == "definition.method" && c.Name == "run");
        Assert.Equal("app::Widget::run()", source[run.NodeRange.Start.Offset..run.NodeRange.End.Offset]);
        Assert.Single(captures, c => c.CaptureName == "reference.call" && c.Name == "move");
        Assert.Single(captures, c => c.CaptureName == "reference.call" && c.Name == "set");
    }

    private static IReadOnlyList<TagCapture> CheckDefinitions(string path, string source, params string[] expected)
    {
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath(path)!, source);
        Assert.False(result.HasSyntaxErrors);
        Assert.All(result.Captures, c => Assert.Equal(c.Name, source[c.NameRange.Start.Offset..c.NameRange.End.Offset]));
        var definitions = SymbolIndex.ProjectDefinitions(path, result.Captures);
        Assert.Equal(expected, definitions.Select(d => $"{d.Kind} {d.Name}"));
        return result.Captures;
    }
}
