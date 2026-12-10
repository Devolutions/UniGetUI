using System.ComponentModel;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Tests.Fixtures.Avalonia.Win32;

namespace UniGetUI.Tests
{
    public class WindowCreationFailureTests
    {
        [Theory]
        [InlineData(8)]
        [InlineData(14)]
        [InlineData(1450)]
        [InlineData(1816)]
        public void MatchesAResourceFailureWhileCreatingAWindow(int error)
        {
            Assert.True(WindowCreationFailure.Matches(WindowImpl.Capture(() => throw new Win32Exception(error))));
        }

        [Fact]
        public void IgnoresOtherErrorsWhileCreatingAWindow()
        {
            Assert.False(WindowCreationFailure.Matches(WindowImpl.Capture(() => throw new Win32Exception(5))));
            Assert.False(WindowCreationFailure.Matches(WindowImpl.Capture(() => throw new InvalidOperationException())));
        }

        [Fact]
        public void IgnoresTheSameErrorElsewhere()
        {
            Exception elsewhere;
            try
            {
                throw new Win32Exception(8);
            }
            catch (Exception ex)
            {
                elsewhere = ex;
            }

            Assert.False(WindowCreationFailure.Matches(elsewhere));
            Assert.False(WindowCreationFailure.Matches(new Win32Exception(8)));
        }
    }
}

namespace UniGetUI.Tests.Fixtures.Avalonia.Win32
{
    internal static class WindowImpl
    {
        public static Exception Capture(Action fail)
        {
            try
            {
                CreateWindow(fail);
            }
            catch (Exception ex)
            {
                return ex;
            }

            throw new InvalidOperationException("Nothing was thrown");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void CreateWindow(Action fail) => fail();
    }
}
