namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The numbers of an editor that has several.
internal interface IVectorNumbers
{
    // Whether they say how large something is, rather than where it is: a drag of the name changes all of them alike.
    bool IsSize { get; }

    // Whether they start as one number while they are the same.
    bool StartsAsOne { get; }

    // Whether all of them are the same where the playhead is.
    IObservable<bool> AreSame { get; }

    // Gives all of them the value of the first.
    void Unite();
}
