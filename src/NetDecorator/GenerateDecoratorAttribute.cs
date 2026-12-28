namespace NetDecorator
{
    [AttributeUsage(AttributeTargets.Class)]
    public class GenerateDecoratorAttribute : Attribute
    {
        public GenerateDecoratorAttribute(Type decorator)
        {
        }
    }
}
