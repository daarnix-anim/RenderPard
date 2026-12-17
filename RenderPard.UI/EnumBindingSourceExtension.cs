using System;
using System.Linq;
using System.Windows.Markup;

namespace RenderPard.UI
{
    public class EnumBindingSourceExtension : MarkupExtension
    {
        private Type? _enumType;

        public Type? EnumType
        {
            get { return _enumType; }
            set
            {
                if (value != _enumType)
                {
                    if (null != value)
                    {
                        Type enumType = Nullable.GetUnderlyingType(value) ?? value;
                        if (!enumType.IsEnum)
                            throw new ArgumentException("Type must be for an Enum.");
                    }
                    _enumType = value;
                }
            }
        }

        public EnumBindingSourceExtension() { }

        public EnumBindingSourceExtension(Type enumType)
        {
            EnumType = enumType;
        }

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            if (null == _enumType)
                throw new InvalidOperationException("The EnumType must be specified.");

            Type actualEnumType = Nullable.GetUnderlyingType(_enumType) ?? _enumType;
            Array rawEnumValues = Enum.GetValues(actualEnumType);
            var distinctValues = rawEnumValues.Cast<object>().Distinct().ToArray();

            Array enumValues = Array.CreateInstance(actualEnumType, distinctValues.Length);
            for (int i = 0; i < distinctValues.Length; i++)
            {
                enumValues.SetValue(distinctValues[i], i);
            }

            if (actualEnumType == _enumType)
                return enumValues;

            Array tempArray = Array.CreateInstance(actualEnumType, enumValues.Length + 1);
            enumValues.CopyTo(tempArray, 1);
            return tempArray;
        }
    }
}
