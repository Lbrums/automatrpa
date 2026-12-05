namespace AutomatRpa.Setup
{
    using System.Collections.Generic;
    using System.ComponentModel;
    using System.Runtime.CompilerServices;

    /// <summary>A class whose properties the interface binds to.</summary>
    public abstract class Observable : INotifyPropertyChanged
    {
        /// <summary>Raised when a property changes.</summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>Sets <paramref name="field"/> and tells the interface when it changed.</summary>
        protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return false;
            }

            field = value;
            this.Raise(name);
            return true;
        }

        /// <summary>Tells the interface that <paramref name="name"/> changed (null: every property).</summary>
        protected void Raise(string? name) => this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
