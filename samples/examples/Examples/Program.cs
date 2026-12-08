using System;
using System.Runtime.InteropServices;

// The input for the pages in docs/passes. Each member gives one or two passes
// something to do; the program prints the same lines before and after.

namespace Examples.Accounts
{
    public sealed class Ledger
    {
        private int _balance;

        public int Balance
        {
            get { return _balance; }
        }

        private void Deposit(int amount, string reason)
        {
            _balance = _balance + amount;
            Console.WriteLine("deposit: " + reason);
        }

        private void Withdraw(int amount, string reason)
        {
            _balance = _balance - amount;
            Console.WriteLine("withdraw: " + reason);
        }

        public void Run()
        {
            Deposit(40, "salary");
            Withdraw(15, "rent");
        }

        public static int Fee(int amount)
        {
            int fee = amount / 20;
            if (fee < 2)
                fee = 2;
            else
                fee = fee + 1;
            return fee;
        }

        public static int Checksum(int seed)
        {
            int total = seed;
            for (int i = 0; i < 4; i++)
            {
                total = total * 31 + i;
            }

            return total;
        }

        public static uint Counter(uint seed)
        {
            uint total = seed;
            for (uint i = 0; i < 4; i++)
            {
                total += i;
            }

            return total;
        }
    }
}

namespace Examples.Platform
{
    internal static class Native
    {
        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentProcessId();
    }
}

namespace Examples
{
    public static class Program
    {
        public static int Main()
        {
            var ledger = new Accounts.Ledger();
            ledger.Run();
            Console.WriteLine("balance: " + ledger.Balance);
            Console.WriteLine("fee: " + Accounts.Ledger.Fee(100));
            Console.WriteLine("checksum: " + Accounts.Ledger.Checksum(7));
            Console.WriteLine("process id is set: " + (Platform.Native.GetCurrentProcessId() != 0));
            if (Accounts.Ledger.Counter(10) != 16)
                throw new InvalidOperationException();
            return 0;
        }
    }
}
